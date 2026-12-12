using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Journal.Client;
using Journal.Contracts;
using Journal.Data;
using Microsoft.EntityFrameworkCore;
using MaterialDesignThemes.Wpf;
using Xunit.Abstractions;
using DataGridTextColumn = System.Windows.Controls.DataGridTextColumn;

namespace Journal.Client.Tests;

public class ClientTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Wpf_resources_and_all_windows_load_on_an_sta_thread()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // This STA host aborts Application startup; install the context normally supplied by the UI message loop.
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Assert.IsType<DispatcherSynchronizationContext>(SynchronizationContext.Current);
                var posted = new List<DispatcherOperation>();
                void CaptureStartup(object? sender, DispatcherHookEventArgs e) => posted.Add(e.Operation);
                Dispatcher.CurrentDispatcher.Hooks.OperationPosted += CaptureStartup;
                App app;
                try { app = new App(); }
                finally { Dispatcher.CurrentDispatcher.Hooks.OperationPosted -= CaptureStartup; }
                // Pump real bindings/rendering without running the application's startup entry point.
                Assert.True(Assert.Single(posted, op => op.Priority == DispatcherPriority.Send).Abort());
                app.InitializeComponent();
                using var data = new ClientDatabase();
                var api = data.Journal;
                VerifyHintAutomationBindings(api);
                VerifyProjectAttachmentActions(api);
                var savedDocument = api.Save(null, new DocumentWrite { IncomingNumber = "ИСХ-104", Sender = "Администрация города", Title = "О согласовании документа" }).GetAwaiter().GetResult();
                var employee = new EmployeeInfo(Guid.NewGuid(), "Сотрудник", true);
                var editor = new DocumentEditorViewModel(api, null, [employee]);
                var stagedPath = Path.Combine(Path.GetDirectoryName(data.Configuration["Storage:Root"])!, "Пример вложения.txt");
                File.WriteAllText(stagedPath, "Синтетическое вложение");
                editor.StageFile(stagedPath);
                Window[] windows = [new MainWindow(api), new EmployeeWindow(api, null), new RegisteredMailSettingsWindow(api, ""),
                    new RegistrationCorrectionWindow(api, savedDocument),
                    new PdfSuggestionsWindow(new PdfImportResult("Синтетический текст первой страницы", "Локальный OCR — проверка подсказок",
                        new PdfSuggestions("Подсказка отправителя", "О согласовании", new DateOnly(2026, 11, 12), "104"), "Сверьте с оригиналом; почерк надёжно не определяется."),
                        new DocumentEditorViewModel(api, savedDocument, [])), new DocumentEditorWindow(editor), new BackupWindow(api), new BackupWindow(api, restoreOnly: true)];
                Assert.True(((Button)windows[^2].FindName("CreateAction")).IsEnabled);
                Assert.False(((Button)windows[^1].FindName("CreateAction")).IsEnabled);
                Assert.True(((Button)windows[^1].FindName("RestoreAction")).IsEnabled);
                foreach (var name in new[] { "LoginWindow", "PasswordWindow", "UserWindow", "UserChoice" })
                    Assert.Null(typeof(App).Assembly.GetType("Journal.Client." + name));
                Assert.Equal("", ((TextBox)windows[2].FindName("Root")).Text);
                Assert.Contains("Сначала сохраните карточку", editor.CopySummary);
                Assert.False(editor.CanCopy);
                Assert.False(editor.CanCorrectRegistration); Assert.True(editor.CanEditRegistrationDate);
                Assert.Equal(savedDocument.Number.ToString(), ((TextBox)windows[3].FindName("Number")).Text);
                Assert.Equal(savedDocument.Year.ToString(), ((TextBox)windows[3].FindName("Year")).Text);
                Assert.Equal(savedDocument.RegistrationDate.ToDateTime(TimeOnly.MinValue), ((DatePicker)windows[3].FindName("RegistrationDate")).SelectedDate);
                Assert.Equal("", ((TextBox)windows[3].FindName("Reason")).Text);
                Assert.Equal(Visibility.Collapsed, ((CheckBox)windows[3].FindName("KeepFolder")).Visibility);
                Assert.Null(windows[4].FindName("UseSender"));
                Assert.Null(windows[4].FindName("RecognizedText"));
                Assert.False(((Button)windows[4].FindName("SelectSender")).IsEnabled);
                Assert.False(((Button)windows[4].FindName("SelectTitle")).IsEnabled);
                Assert.False(((TextBox)windows[4].FindName("SenderValue")).IsReadOnly);
                foreach (var window in windows)
                {
                    window.Measure(new Size(1200, 850)); window.Arrange(new Rect(0, 0, 1200, 850)); window.UpdateLayout();
                    Assert.NotNull(window.Content);
                    Assert.NotNull(window.TryFindResource("MaterialDesignOutlinedTextBox"));
                    Assert.NotNull(window.TryFindResource("MaterialDesign.Brush.Primary"));
                    Assert.Equal(WindowStyle.SingleBorderWindow, window.WindowStyle);
                    Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
                    if (window is not MainWindow) window.Owner = windows[0];
                    window.Show();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    WindowLayoutTests.AssertNativeChromeAndBounds(window);
                    Capture(window, window.GetType().Name);
                }
                 VerifyBackupAccessibleName(api, windows[0]);
                 VerifyDeletionChoices(windows[0]);
                 VerifyRegistrationNumberFields(api, windows[0]);
                VerifyPdfSelection(api, windows[0]);
                VerifyWordSelection(windows[0]);
                var queue = new NetworkQueueWindow(api, () => null, _ => { }) { Owner = windows[0], Width = 540, Height = 400 };
                queue.Show();
                try
                {
                    var refresh = (Button)queue.FindName("RefreshAction");
                    WaitFor(() => refresh.IsEnabled);
                    queue.UpdateLayout();
                    Assert.Contains("Нет незавершённых", ((TextBlock)queue.FindName("Status")).Text);
                    Assert.False(((Button)queue.FindName("RetryAction")).IsEnabled);
                    AssertInViewport(refresh, (FrameworkElement)queue.Content);
                    var close = (Button)queue.FindName("CloseAction");
                    AssertInViewport(close, (FrameworkElement)queue.Content);
                    Assert.Equal(refresh.TranslatePoint(new Point(), queue).Y, close.TranslatePoint(new Point(), queue).Y);
                    Capture(queue, "NetworkQueue-compact");
                }
                finally { queue.Close(); }
                var main = (MainWindow)windows[0];
                var searchField = (TextBox)main.FindName("SearchBox");
                Assert.Equal(48, searchField.ActualHeight, 1);
                Assert.True(((TextBox)windows[4].FindName("SenderValue")).ActualHeight >= 70);
                var mainVm = (MainViewModel)main.DataContext;
                WaitUntilIdle(mainVm);
                Assert.Single(mainVm.Documents);
                var documentsGrid = (DataGrid)main.FindName("DocumentsGrid");
                documentsGrid.ScrollIntoView(mainVm.Documents[0]);
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var titleCell = (TextBlock)documentsGrid.Columns.Single(c => Equals(c.Header, "Название")).GetCellContent(mainVm.Documents[0]);
                Assert.Equal("О согласовании документа", titleCell.Text);
                Assert.Equal(titleCell.Text, titleCell.ToolTip);
                var mainTabs = (TabControl)main.FindName("Tabs");
                Assert.Equal(8, mainTabs.Items.Count);
                Assert.Equal(new[] { "Входящие", "Исходящие", "Служебные и докладные", "Приказы организации", "Приказы о командировках", "Проекты", "Сотрудники", "История изменений" }, mainTabs.Items.OfType<TabItem>().Select(t => t.Header));
                Assert.All(mainTabs.Items.OfType<TabItem>(), tab => Assert.Equal(Visibility.Visible, tab.Visibility));
                Assert.DoesNotContain(Descendants<Button>(main), b => Equals(b.Content, "Выйти") || Equals(b.Content, "Сменить пароль"));
                for (var i = 0; i < mainTabs.Items.Count; i++)
                {
                    mainTabs.SelectedIndex = i;
                    WaitUntilIdle(mainVm);
                    main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Capture(main, $"Main-tab-{i}");
                }
                AuditDetailsTests.VerifyWindow(main);
                output.WriteLine("Audit history: read-only changes, literal text, raw JSON, fallback messages and compact layout verified.");
                mainTabs.SelectedIndex = 0;
                WaitUntilIdle(mainVm);
                main.Dispatcher.Invoke(() => VerifyJournalWorkspace(main));
                VerifyServerSorting(main);
                main.Dispatcher.Invoke(() => VerifyCreateBasedOn(api, main));
                output.WriteLine("Create based on: independent editable drafts and accessible skipped-assignments warnings rendered in all five sections and both memo types.");
                VerifyTableStates(main);
                VerifyCompactDialogs(windows[1..4]);
                Assert.Equal(DateTime.Today, Assert.Single(editor.Employees).TransferDate);
                Assert.Equal(DateTime.Today, editor.RegistrationDate);
                Assert.False(editor.CanManageFiles); Assert.True(editor.CanSave);
                Assert.Equal(Visibility.Collapsed, ((TextBlock)windows[5].FindName("BasedOnWarning")).Visibility);
                windows[5].Show();
                windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var tabs = ((DockPanel)windows[5].Content).Children.OfType<TabControl>().Single();
                var fields = (StackPanel)((ScrollViewer)((TabItem)tabs.Items[0]).Content).Content;
                var titleBox = fields.Children.OfType<TextBox>().Single(t => Equals(HintAssist.GetHint(t), "Название"));
                Assert.DoesNotContain(fields.Children.OfType<TextBox>(), t => HintAssist.GetHint(t)?.ToString()?.Contains('*') == true);
                var dates = new[] { (DatePicker)windows[5].FindName("RegistrationDatePicker"), (DatePicker)windows[5].FindName("IncomingDatePicker") };
                var assignments = (ItemsControl)windows[5].FindName("Assignments");
                Assert.Equal(new[] { "Реквизиты", "Передача", "Файлы · 1" }, tabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible).Select(t => t.Header));
                Assert.Same(ApplicationCommands.Save, ((Button)windows[5].FindName("SaveDocumentAction")).Command);
                Assert.Equal("Карточка не сохранена", ((TextBlock)windows[5].FindName("LocalSaveStatus")).Text);
                var registrationDetails = (Expander)windows[5].FindName("RegistrationDetails");
                Assert.False(registrationDetails.IsExpanded);
                ChangeExpansionAndWait(registrationDetails, expanded: true);
                Assert.True(((StackPanel)registrationDetails.Content).Children.OfType<TextBlock>().All(t => t.IsVisible));
                ChangeExpansionAndWait(registrationDetails, expanded: false);
                var import = (Button)windows[5].FindName("ImportAction");
                Assert.True(import.IsVisible); Assert.Equal(2, import.ContextMenu.Items.Count);
                Assert.Equal(import.ToolTip, new ButtonAutomationPeer(import).GetHelpText());
                Assert.DoesNotContain(tabs.Items.OfType<TabItem>(), t => Equals(t.Header, "Видимость"));
                windows[5].Width = windows[5].MinWidth; windows[5].Height = windows[5].MinHeight;
                windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(((ScrollViewer)((TabItem)tabs.Items[0]).Content).ScrollableHeight > 0);
                var registrationLabel = (Label)windows[5].FindName("RegistrationDateLabel");
                var registrationPicker = (DatePicker)windows[5].FindName("RegistrationDatePicker");
                Assert.Equal("Дата регистрации *", registrationLabel.Content);
                Assert.Same(registrationPicker, registrationLabel.Target);
                foreach (var date in new DateTime?[] { null, DateTime.Today })
                {
                    editor.RegistrationDate = date;
                    registrationPicker.Focus();
                    windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.True(registrationLabel.IsVisible);
                    Assert.True(registrationLabel.ActualHeight >= 16);
                    var labelBounds = registrationLabel.TransformToAncestor((Visual)((TabItem)tabs.Items[0]).Content).TransformBounds(new Rect(registrationLabel.RenderSize));
                    Assert.True(new Rect(((ScrollViewer)((TabItem)tabs.Items[0]).Content).RenderSize).Contains(labelBounds));
                }
                output.WriteLine("Registration label is visible and associated with its picker, both with a date and empty, including keyboard focus.");
                Capture(windows[5], "Editor-compact");
                foreach (var tab in tabs.Items.OfType<TabItem>().Where(t => t.Visibility == Visibility.Visible))
                {
                    tabs.SelectedItem = tab;
                    windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Capture(windows[5], $"Editor-tab-{tabs.SelectedIndex}");
                }
                 var files = (Grid)windows[5].FindName("FilesPane");
                var attachments = (DataGrid)windows[5].FindName("AttachmentsGrid");
                var fileActions = (WrapPanel)windows[5].FindName("FileActions");
                Assert.InRange(fileActions.Children.OfType<Button>().Count(), 1, 5);
                var sharedDetails = (Expander)windows[5].FindName("SharedCopyDetails");
                Assert.False(sharedDetails.IsVisible);
                Assert.True(files.AllowDrop);
                Wait(((DocumentEditorWindow)windows[5]).DropFilesAsync(new DataObject(DataFormats.FileDrop, new[] { stagedPath, stagedPath })));
                Assert.Single(editor.Attachments);
                foreach (var action in new[] { "SharedCopyAction", "MoveFolderAction" })
                {
                    var button = (Button)windows[5].FindName(action);
                    Assert.False(button.IsVisible); Assert.False(button.IsEnabled);
                }
                var fileMenu = ((Button)windows[5].FindName("MoreFileActions")).ContextMenu;
                ((Button)windows[5].FindName("MoreFileActions")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(fileMenu.IsOpen);
                 var downloadFile = fileMenu.Items.OfType<MenuItem>().Single(item => item.Name == "DownloadFileAction");
                 var deleteFile = fileMenu.Items.OfType<MenuItem>().Single(item => item.Name == "DeleteFileAction");
                 Assert.False(downloadFile.IsEnabled); Assert.False(deleteFile.IsEnabled);
                editor.SelectedAttachment = editor.Attachments[0];
                windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(editor.CanDeleteAttachment); Assert.False(editor.CanReadAttachment);
                 Assert.False(downloadFile.IsEnabled); Assert.True(deleteFile.IsEnabled);
                fileMenu.IsOpen = false;
                 Assert.True(attachments.ActualHeight >= 90, $"Attachments height: {attachments.ActualHeight}");
                Assert.Single(attachments.Items);
                var attachmentScroll = Descendants<ScrollViewer>(attachments).First();
                Assert.Equal(new[] { "Имя файла", "Размер", "Общая копия" }, attachments.Columns.Select(c => c.Header));
                Assert.Equal(0, attachmentScroll.ScrollableWidth, 1);
                foreach (var column in attachments.Columns)
                {
                    attachments.ScrollIntoView(editor.Attachments[0], column);
                    windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var cell = Descendants<DataGridCell>(attachments).Single(c => c.Column == column);
                    cell.BringIntoView();
                    windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    AssertInViewport(cell, attachmentScroll); AssertInViewport(cell, files);
                    Assert.True(cell.Focus());
                }
                output.WriteLine($"Editor compact {windows[5].ActualWidth:F0} x {windows[5].ActualHeight:F0}: all attachment columns visible without horizontal scrolling.");
                Capture(windows[5], "Editor-files-compact-scrolled");
                VerifySharedCopyDisclosure(api, savedDocument, main);
                tabs.SelectedIndex = 0;
                editor.IsBusy = true;
                windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(titleBox.IsReadOnly); Assert.All(dates, d => Assert.False(d.IsEnabled));
                Assert.False(assignments.IsEnabled);
                WindowLayoutTests.RequestNativeClose(windows[5]);
                Assert.True(windows[5].IsVisible);
                editor.IsBusy = false;
                windows[5].Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.False(titleBox.IsReadOnly); Assert.All(dates, d => Assert.True(d.IsEnabled));
                Assert.True(assignments.IsEnabled);
                var original = new DocumentDetail { Id = Guid.NewGuid(), Version = 1, Title = "Старое название", RegistrationDate = new DateOnly(2026, 1, 1), Year = 2026 };
                var versioned = new DocumentEditorViewModel(api, original, []);
                Assert.Throws<InvalidOperationException>(() => versioned.Apply(new DocumentDetail { Id = original.Id, Version = 3, Title = "Чужое изменение" }));
                Assert.Equal(1, versioned.Current!.Version); Assert.Equal("Старое название", versioned.Title);
                versioned.Apply(new DocumentDetail { Id = original.Id, Version = 2, Title = original.Title });
                Assert.Equal(2, versioned.Current.Version);
                versioned.ApplyCopyStatus(new DocumentDetail { Id = original.Id, Version = 2,
                    SharedCopy = new SharedCopyInfo(@"D:\Test\2026\1", false, 0, 1, "Нет диска", DateTimeOffset.UtcNow) });
                Assert.Contains("Нет диска", versioned.CopySummary); Assert.Contains("Повторить", versioned.CopyAction);
                Assert.True(versioned.CanCopy);
                Assert.Throws<InvalidOperationException>(() => versioned.ApplyCopyStatus(new DocumentDetail { Id = original.Id, Version = 3 }));
                Assert.Equal(2, versioned.Current.Version);
                using var other = new LocalJournal(data.Configuration);
                other.OpenLocal().GetAwaiter().GetResult();
                var editable = new DocumentEditorViewModel(other, new DocumentDetail
                { Id = Guid.NewGuid(), Year = 2026, Number = 1, RegistrationDate = new DateOnly(2026, 1, 1) }, [employee]);
                Assert.False(editable.IsReadOnly); editable.IsDirty = true; Assert.True(editable.CanSave);
                var readOnly = new DocumentEditorViewModel(other, new DocumentDetail
                { Id = Guid.NewGuid(), Year = 2026, Number = 1, RegistrationDate = new DateOnly(2026, 1, 1), IsArchived = true, Employees = [new Assignment(employee.Id, null)] }, [employee]);
                Assert.True(readOnly.IsReadOnly); Assert.False(readOnly.CanSave); Assert.False(readOnly.CanManageFiles);
                Assert.Equal("Архив — только чтение", readOnly.State);
                Assert.Null(Assert.Single(readOnly.Employees).TransferDate);
                main.Dispatcher.Invoke(() => VerifyOutgoingWindows(api, main));
                main.Dispatcher.Invoke(() => VerifyMemoWindows(api, main));
                main.Dispatcher.Invoke(() => VerifyOrderWindows(api, main));
                main.Dispatcher.Invoke(() => VerifyTripOrderWindows(api, main));
                main.Dispatcher.Invoke(() => VerifySectionNavigation(main));
                VerifyCustomerOrders(api, main, savedDocument.Id);
                output.WriteLine("Customer orders: applied search and F5 routing, create/open commands and linking the original mail row verified.");
                mainTabs.SelectedItem = main.FindName("StaffTab");
                mainVm.IsBusy = true;
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.False(mainTabs.IsEnabled);
                ApplicationCommands.Find.Execute(null, main);
                Assert.Same(main.FindName("StaffTab"), mainTabs.SelectedItem);
                WindowLayoutTests.RequestNativeClose(main);
                Assert.True(main.IsVisible);
                mainVm.IsBusy = false;
                ApplicationCommands.Find.Execute(null, main);
                Assert.Same(main.FindName("JournalTab"), mainTabs.SelectedItem);
                main.Width = 1440; main.Height = 900;
                WindowLayout.Fit(main, center: true);
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                WindowLayoutTests.AssertNativeChromeAndBounds(main);
                foreach (var window in windows)
                {
                    window.WindowState = WindowState.Maximized;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(WindowState.Maximized, window.WindowState);
                    window.WindowState = WindowState.Minimized;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(WindowState.Minimized, window.WindowState);
                    window.WindowState = WindowState.Normal;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }
                VerifyFileDrop(api, stagedPath);
                editor.IsDirty = false;
                app.Shutdown(); complete.SetResult();
            }
            catch (Exception ex) { complete.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await complete.Task;
    }

    private static void VerifyFileDrop(LocalJournal api, string first)
    {
        var folder = Path.GetDirectoryName(first)!;
        var second = Path.Combine(folder, "Второе вложение.txt");
        using (var file = File.Open(second, FileMode.CreateNew)) file.WriteByte(42);
        Wait(Assert.ThrowsAsync<ArgumentException>(() => DocumentEditorViewModel.InspectFilesAsync([first, folder])));

        var saved = api.Save(null, new() { Title = "Проверка добавления группы файлов" }).GetAwaiter().GetResult();
        var vm = new DocumentEditorViewModel(api, saved, []);
        var card = new DocumentEditorWindow(vm);
        var files = new DataObject(DataFormats.FileDrop, new[] { first, second });
        vm.IsDirty = true;
        Wait(card.DropFilesAsync(files));
        vm.IsDirty = false;
        Wait(card.DropFilesAsync(new DataObject(DataFormats.Text, first)));
        Assert.Empty(vm.Attachments);
        Wait(card.DropFilesAsync(files));
        Assert.Equal(saved.Version + 2, vm.Current!.Version);
        Assert.Equal(2, vm.Attachments.Count);
        Assert.False(vm.IsBusy); Assert.Null(vm.OperationProgress);
        var result = api.Search(new DocumentFilter { Title = saved.Title }).GetAwaiter().GetResult();
        Assert.Equal(2, Assert.Single(result.Items).AttachmentCount);
        card.Close();
    }

    private static void VerifyBackupAccessibleName(LocalJournal api, Window owner)
    {
        var path = Path.Combine(Path.GetDirectoryName(api.DatabasePath)!, "Доступная копия.journalbackup");
        var saved = api.CreateBackup(path).GetAwaiter().GetResult();
        var window = new BackupWindow(api) { Owner = owner };
        try
        {
            window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var label = (TextBlock)window.FindName("LastBackup");
            var peer = UIElementAutomationPeer.CreatePeerForElement(label)!;
            Assert.Contains(path, label.Text);
            Assert.Contains(saved.VerifiedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss zzz"), label.Text);
            Assert.Equal(label.Text, peer.GetName());
            label.Text = "Новая дата 15.11.2026 12:34:56 +03:00\nD:\\Synthetic\\Новая копия.journalbackup";
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(label.Text, peer.GetName());
        }
        finally { window.Close(); }
    }

    private static void VerifyRegistrationNumberFields(LocalJournal api, Window owner)
    {
        foreach (var (outgoing, memo) in new[] { (false, false), (true, false), (false, true) })
        {
            var vm = new DocumentEditorViewModel(api, null, [], outgoing ? JournalKind.Outgoing : memo ? JournalKind.Memo : JournalKind.Incoming);
            var window = new DocumentEditorWindow(vm) { Owner = owner, Width = 640, Height = 480 };
            try
            {
                window.Show(); Wait(vm.RegistrationSuggestionTask);
                var number = (TextBox)window.FindName("RegistrationNumberBox");
                var label = (Label)window.FindName("RegistrationNumberLabel");
                var notice = (TextBlock)window.FindName("RegistrationNumberNotice");
                var refresh = (Button)window.FindName("SuggestRegistrationNumberAction");
                Assert.True(number.IsEnabled); Assert.False(number.IsReadOnly); Assert.Same(number, label.Target);
                Assert.Equal(vm.RegistrationNumberText, number.Text); Assert.Equal(20, number.MaxLength);
                Assert.False(((Button)window.FindName("CorrectRegistrationAction")).IsVisible);
                Assert.Equal(label.Content, new TextBoxAutomationPeer(number).GetName());
                Assert.True(refresh.IsVisible && refresh.IsEnabled); Assert.Same(vm.SuggestRegistrationNumberCommand, refresh.Command);
                vm.RegistrationDate = new(2300, 1, 1); var previous = vm.RegistrationSuggestionTask;
                vm.RegistrationDate = new(2301, 1, 1); number.Text = "37";
                Wait(Task.WhenAll(previous, vm.RegistrationSuggestionTask));
                Assert.Equal("37", vm.RegistrationNumberText); Assert.Contains("2301", label.Content.ToString());
                Assert.Contains("Ручной номер не заменён", notice.Text);
                Assert.Equal(notice.Text, UIElementAutomationPeer.CreatePeerForElement(notice)!.GetName());
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(notice));
                number.BringIntoView(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(number.Focus()); AssertInViewport(number, (ScrollViewer)window.FindName("RequisitesScroll"));
                Capture(window, $"Editor-manual-number-{(memo ? "memo" : outgoing ? "outgoing" : "incoming")}");
                vm.RegistrationNumberError = "Номер уже использован. Введённый номер не заменён.";
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal("37", number.Text); Assert.Equal(vm.RegistrationNumberError, notice.Text);
                Assert.Contains(vm.RegistrationNumberError, ((TextBlock)window.FindName("LocalSaveStatus")).Text);
                Wait(vm.SuggestRegistrationNumberCommand.ExecuteAsync(null));
                Assert.Equal("1", number.Text); Assert.Contains("не бронь", notice.Text);
                number.Text = "0";
                ApplicationCommands.Save.Execute(null, window);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var error = (TextBlock)window.FindName("FormNotice");
                Assert.True(error.IsVisible); Assert.Contains("номер", error.Text);
                Assert.True(number.IsKeyboardFocusWithin); Assert.Null(vm.Current);
                number.Text = "1"; Assert.False(error.IsVisible);
                vm.IsBusy = true; window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.False(number.IsEnabled); Assert.False(refresh.IsEnabled);
                vm.IsBusy = false;
                vm.Apply(new() { Id = Guid.NewGuid(), Number = 12, Year = 2301, RegistrationDate = new(2301, 1, 1),
                    Version = 1, CreatedAt = DateTimeOffset.UtcNow, Kind = vm.Kind, NomenclatureCode = outgoing ? "07" : "" });
                vm.IsDirty = false;
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal("12", number.Text); Assert.False(number.IsEnabled); Assert.False(refresh.IsVisible);
                Assert.True(((Button)window.FindName("CorrectRegistrationAction")).IsEnabled);
            }
            finally { vm.IsDirty = false; vm.IsBusy = false; window.Close(); }
        }

    }

    private static void Wait(Task task)
    {
        if (!task.IsCompleted) WaitFor(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private void VerifyHintAutomationBindings(LocalJournal api)
    {
        var source = PresentationTraceSources.DataBindingSource;
        var previousLevel = source.Switch.Level;
        // WPF otherwise skips binding traces when no debugger is attached.
        PresentationTraceSources.Refresh();
        using var messages = new StringWriter();
        using var listener = new TextWriterTraceListener(messages);
        source.Listeners.Add(listener);
        source.Switch.Level = SourceLevels.Warning;
        try
        {
            var probe = new TextBox { Style = null };
            probe.SetBinding(TextBox.TextProperty, new Binding("MissingTraceProbe") { Source = new object() });
            Assert.Contains("MissingTraceProbe", messages.ToString());
            BindingOperations.ClearAllBindings(probe);
            messages.GetStringBuilder().Clear();

            var hints = new ContentControl { Tag = "Явное имя" };
            Control[] hintedControls = [new TextBox(), new DatePicker(), new ComboBox()];
            Control[] namedControls = [new TextBox(), new DatePicker(), new ComboBox()];
            var fields = new StackPanel();
            foreach (var control in hintedControls.Concat(namedControls))
            {
                control.SetBinding(HintAssist.HintProperty, new Binding(nameof(hints.Content)) { Source = hints });
                fields.Children.Add(control);
            }
            foreach (var control in namedControls)
                control.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(hints.Tag)) { Source = hints });
            var host = new Window { Content = fields, Width = 400, Height = 600 };
            try
            {
                host.Show();
                foreach (var hint in new[] { null, "Динамическая подсказка", null, "", "Новая подсказка" })
                {
                    hints.Content = hint;
                    hints.Tag = "Явное имя " + hint;
                    host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    foreach (var control in hintedControls)
                    {
                        AssertName(control, hint ?? "");
                        Assert.Equal(BindingStatus.Active, control.GetBindingExpression(AutomationProperties.NameProperty)!.Status);
                    }
                    foreach (var control in namedControls) AssertName(control, (string)hints.Tag);
                }
            }
            finally { host.Close(); }

            foreach (var (outgoing, memo, title) in new[] { (false, false, "Название"), (true, false, "Тема"), (false, true, "Тема *") })
            {
                var editor = new DocumentEditorViewModel(api, null, [], outgoing ? JournalKind.Outgoing : memo ? JournalKind.Memo : JournalKind.Incoming);
                if (memo) editor.MemoType = "report";
                var window = new DocumentEditorWindow(editor);
                try
                {
                    window.Show();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    foreach (var (name, expected) in new[]
                    {
                        ("NomenclatureCodePicker", "Код номенклатуры 01–07"),
                        ("RegistrationDatePicker", "Дата регистрации *"),
                        ("TitleBox", title),
                        ("IncomingDatePicker", "Дата входящего"),
                        ("IncomingNumberBox", "№ входящего отправителя")
                    })
                        AssertName((UIElement)window.FindName(name), expected);
                    foreach (var control in Descendants<Control>(window).Where(c => c.TemplatedParent is null && HintAssist.GetHint(c) is string { Length: > 0 }))
                        AssertName(control, (string)HintAssist.GetHint(control));
                }
                finally { editor.IsDirty = false; window.Close(); }
            }
            listener.Flush();
            Assert.True(messages.ToString().Length == 0, messages.ToString());
            output.WriteLine("Hint/name bindings: no WPF binding warnings/errors; explicit and dynamic names verified through UI Automation peers for all three field styles and document types.");
        }
        finally
        {
            source.Listeners.Remove(listener);
            source.Switch.Level = previousLevel;
        }

        static void AssertName(UIElement control, string expected)
        {
            Assert.Equal(expected, AutomationProperties.GetName(control));
            Assert.Equal(expected, UIElementAutomationPeer.CreatePeerForElement(control)!.GetName());
        }
    }

    private void VerifyJournalWorkspace(MainWindow main)
    {
        var vm = (MainViewModel)main.DataContext;
        var grid = (DataGrid)main.FindName("DocumentsGrid");
        var workspace = (Grid)main.FindName("JournalWorkspace");
        var actions = (Grid)main.FindName("DocumentActions");
        var search = (TextBox)main.FindName("SearchBox");
        var filtersButton = (Button)main.FindName("FiltersAction");
        var buttons = Descendants<Button>(actions).Where(b => b.TemplatedParent is null).ToArray();
        Assert.Equal(new[] { "Найти", "Фильтры", "Просмотр", "Создать", "Ещё" }, buttons.Select(b => b.Content));
        Assert.Equal("Создать", Assert.Single(buttons, b => b.Style == main.FindResource("PrimaryButton")).Content);
        Assert.Equal(new[] { "№", "Регистрация", "Название", "Отправитель", "Дата входящего" },
            grid.Columns.Where(c => c.Visibility == Visibility.Visible).Take(5).Select(c => c.Header));
        Assert.True(grid.Columns[0].IsFrozen);
        Assert.Same(vm.SearchCommand, Assert.Single(search.InputBindings.OfType<KeyBinding>()).Command);
        Assert.Same(ApplicationCommands.Open, Assert.Single(grid.InputBindings.OfType<KeyBinding>()).Command);
        Assert.Contains(main.CommandBindings.OfType<CommandBinding>(), b => b.Command == ApplicationCommands.Find);
        var refresh = Assert.IsType<RoutedUICommand>(Assert.Single(main.InputBindings.OfType<KeyBinding>(), b => b.Key == Key.F5).Command);
        Assert.Same(NavigationCommands.Refresh, refresh);
        foreach (var (width, height, minimumShare) in new[] { (1360d, 780d, .70), (760d, 520d, .55) })
        {
            main.Width = width; main.Height = height;
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            AssertSectionHeaders(main);
            Assert.InRange(grid.ActualHeight / workspace.ActualHeight, minimumShare, 1);
            Assert.InRange(grid.ActualHeight / ((FrameworkElement)main.Content).ActualHeight, width == 760 ? .45 : .60, 1);
            Assert.True(grid.ActualHeight >= 142);
            Assert.Equal(48, search.ActualHeight, 1);
            Assert.Equal(width == 1360, ((Button)main.FindName("PreviewAction")).IsVisible);
            Assert.All(buttons.Where(b => b.Name != "PreviewAction" || width == 1360), b =>
            {
                Assert.True(b.IsVisible && b.Focusable);
                Assert.Equal(search.ActualHeight / 2 + search.TranslatePoint(new(), actions).Y,
                    b.ActualHeight / 2 + b.TranslatePoint(new(), actions).Y, 0);
            });
            var gridScroll = Descendants<ScrollViewer>(grid).First();
            gridScroll.ScrollToLeftEnd();
            grid.ScrollIntoView(vm.Documents[0]);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            foreach (var column in grid.Columns.Where(c => c.Visibility == Visibility.Visible).Take(5))
                AssertInViewport((FrameworkElement)column.GetCellContent(vm.Documents[0]), gridScroll);
            output.WriteLine($"Journal {width} x {height}: table {grid.ActualHeight:F0}/{workspace.ActualHeight:F0} DIP ({grid.ActualHeight / workspace.ActualHeight:P0} of workspace).");
            Capture(main, width == 760 ? "Main-compact" : "Main-table-first");
            var preview = (FrameworkElement)main.FindName("QuickPreview");
            if (width == 1360)
            {
                var previous = vm.SelectedDocument;
                vm.SelectedDocument = vm.Documents[0];
                var moreActions = (Button)main.FindName("MoreDocumentActions");
                var openPreview = moreActions.ContextMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Быстрый просмотр"));
                openPreview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var body = (FrameworkElement)main.FindName("QuickPreviewBody");
                WaitFor(() => body.DataContext is not null && preview.Opacity == 1);
                Assert.True(preview.IsVisible);
                Assert.Contains(Descendants<TextBlock>(body), block => block.Text == vm.Documents[0].Title);
                var details = Assert.Single(Descendants<TextBlock>(body), block => block.Text.Contains("№ входящего: ИСХ-104"));
                Assert.Equal(FontWeights.Normal, grid.FontWeight);
                Assert.Equal(FontWeights.Normal, details.FontWeight);
                Assert.Equal(main.FindResource("InkBrush"), details.Foreground);
                Assert.True(grid.IsKeyboardFocusWithin);
                Assert.True(grid.ActualWidth >= 640);
                Capture(main, "Main-preview");
                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                InputManager.Current.ProcessInput(escape);
                Assert.True(escape.Handled);
                Assert.False(preview.IsVisible);
                Assert.True(grid.IsKeyboardFocusWithin);
                ((Button)main.FindName("PreviewAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitFor(() => body.DataContext is not null);
                vm.SelectedDocument = previous;
            }
            else Assert.False(preview.IsVisible);
        }
        Assert.Contains(Descendants<ScrollViewer>(grid), s => s.ScrollableWidth > 0);
        var more = (Button)main.FindName("MoreDocumentActions");
        Assert.NotNull(new ButtonAutomationPeer(more).GetPattern(PatternInterface.Invoke));
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var menu = more.ContextMenu;
        Assert.True(menu.IsOpen); Assert.Same(vm, menu.DataContext);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(16, items.Length);
        Assert.Equal("Создать на основе…", items[1].Header);
        Assert.Equal("Проверить обновления приложения…", items[^2].Header);
        Assert.Equal("Резервная копия…", items[^1].Header);
        Assert.All(items, item => Assert.True(item.IsVisible && item.Focusable));
        Assert.Same(ApplicationCommands.Open, items[0].Command); Assert.Same(more, items[0].CommandTarget);
        Assert.Same(vm.ArchiveCommand, items[5].Command); Assert.Same(vm.RestoreCommand, items[6].Command); Assert.Same(vm.DeleteCommand, items[7].Command);
        Assert.Same(vm.RefreshCommand, items[8].Command);
        vm.SelectedDocument = null;
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.All(items.Take(8), item => Assert.False(item.IsEnabled));
        vm.SelectedDocument = vm.Documents[0];
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.All(items.Take(6), item => Assert.True(item.IsEnabled));
        Assert.False(items[6].IsEnabled); Assert.False(items[7].IsEnabled);
        Assert.Contains("только из архива", items[7].Header.ToString());
        var archived = vm.Documents[0] with { Id = Guid.NewGuid(), IsArchived = true };
        vm.Documents.Add(archived); vm.SelectedDocument = archived;
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.False(items[5].IsEnabled); Assert.True(items[6].IsEnabled); Assert.True(items[7].IsEnabled);
        vm.Documents.Remove(archived); menu.IsOpen = false;

        var originalFilter = vm.AppliedFilter;
        var tableHeight = grid.ActualHeight;
        var checkFilters = main.Dispatcher.InvokeAsync(() =>
        {
            var dialog = Application.Current.Windows.OfType<SearchFiltersWindow>().Single(w => w.IsVisible);
            try
            {
                Assert.Same(main, dialog.Owner); Assert.Same(vm, dialog.DataContext);
                WindowLayoutTests.AssertNativeChromeAndBounds(dialog);
                dialog.Width = 430; dialog.Height = 360;
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var scroll = (ScrollViewer)dialog.FindName("FiltersScroll");
                Assert.True(scroll.ScrollableHeight > 0); Assert.True(scroll.ViewportHeight >= 100);
                var applied = (TextBlock)dialog.FindName("AppliedFilters");
                var appliedScroll = (ScrollViewer)dialog.FindName("AppliedFiltersScroll");
                Assert.True(appliedScroll.IsVisible); Assert.Equal(vm.AppliedFilterSummary, applied.Text);
                Assert.True(appliedScroll.TransformToAncestor(dialog).Transform(new Point()).X <
                    ((Button)dialog.FindName("ApplyFilters")).TransformToAncestor(dialog).Transform(new Point()).X);
                Assert.Equal(tableHeight, grid.ActualHeight, 1);
                var sender = Descendants<TextBox>(dialog).Single(t => Equals(HintAssist.GetHint(t), "Отправитель"));
                sender.Text = "Администрация";
                var state = Descendants<ComboBox>(dialog).Single(c => Equals(HintAssist.GetHint(c), "Состояние"));
                state.SelectedValue = "all";
                var copy = (ComboBox)dialog.FindName("SharedCopyFilter");
                Assert.Equal(new[] { "Все", "Не подтверждена", "Требует внимания", "Завершена" }, vm.SharedCopyStates.Values);
                Assert.Equal("Общая копия", AutomationProperties.GetName(copy));
                Assert.Null(main.FindName("SharedCopyFilter")); Assert.True(copy.IsVisible);
                copy.SelectedValue = "unconfirmed"; Assert.Equal("unconfirmed", vm.SharedCopy);
                var date = Descendants<DatePicker>(dialog).Single(d => Equals(HintAssist.GetHint(d), "Регистрация с"));
                Assert.Equal(search.ActualHeight, date.ActualHeight, 1); Assert.Equal(search.ActualHeight, state.ActualHeight, 1);
                foreach (var field in new FrameworkElement[] { copy, sender, (ComboBox)dialog.FindName("PageSizeChoice") })
                {
                    field.BringIntoView(); field.Focus();
                    main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    AssertInViewport(field, scroll); Assert.True(field.IsKeyboardFocusWithin);
                }
                Assert.All(Descendants<TextBox>(dialog).Where(t => t.TemplatedParent is null && HintAssist.GetHint(t)?.ToString() is { Length: > 0 }), t => Assert.NotEmpty(AutomationProperties.GetName(t)));
                Capture(dialog, "Filters-compact-scrolled");
            }
            finally { dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        filtersButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        checkFilters.Task.GetAwaiter().GetResult();
        Assert.Same(originalFilter, vm.AppliedFilter); Assert.True(vm.HasPendingFilters);
        Assert.True(((TextBlock)main.FindName("PendingFiltersStatus")).IsVisible);
        var apply = new SearchFiltersWindow(vm) { Owner = main };
        apply.Show();
        Assert.Equal("all", vm.Archive); Assert.Equal(50, vm.PageSize); Assert.Equal("number", vm.Sort);
        ((Button)apply.FindName("ApplyFilters")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntilIdle(vm); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.False(apply.IsVisible); Assert.False(vm.HasPendingFilters);
        Assert.Equal("Администрация", vm.AppliedFilter!.Sender); Assert.Equal("all", vm.AppliedFilter.Archive);
        Assert.Equal("unconfirmed", vm.AppliedFilter.SharedCopy);
        Assert.Single(vm.Documents);
        Assert.Contains("3", filtersButton.Content.ToString());
        Assert.Contains("Все", ((TextBlock)main.FindName("AppliedFiltersStatus")).Text);
        Assert.True(((Button)main.FindName("MoreConditions")).IsVisible);
        Capture(main, "Main-conditions-compact");
        Assert.Contains("Отправитель: Администрация", vm.AppliedFilterSummary);
        Assert.Contains("Общая копия: Не подтверждена", vm.AppliedFilterSummary);
        vm.Sender = "Не применять";
        var rowBeforeRefresh = Assert.Single(vm.Documents);
        PressKey(main, search, Key.F5); WaitUntilIdle(vm);
        Assert.Equal("Администрация", vm.AppliedFilter.Sender); Assert.True(vm.HasPendingFilters);
        Assert.NotSame(rowBeforeRefresh, Assert.Single(vm.Documents));
        var reset = new SearchFiltersWindow(vm) { Owner = main };
        reset.Show();
        ((Button)reset.FindName("ResetFilters")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntilIdle(vm); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.False(reset.IsVisible); Assert.False(vm.HasPendingFilters);
        Assert.Equal("active", vm.AppliedFilter.Archive); Assert.Equal("", vm.Sender);
        Assert.Equal("all", vm.SharedCopy); Assert.Equal("all", vm.AppliedFilter.SharedCopy);
        Assert.Equal("Фильтры", filtersButton.Content);
        Assert.Equal(Visibility.Collapsed, ((TextBlock)main.FindName("PendingFiltersStatus")).Visibility);

        vm.Text = "Несуществующий документ";
        vm.SearchCommand.Execute(null); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var empty = (TextBlock)main.FindName("EmptySearchStatus");
        var resetApplied = (Button)main.FindName("ResetAppliedFilters");
        Assert.True(empty.IsVisible && resetApplied.IsVisible);
        Assert.Equal("По этим условиям ничего не найдено.", empty.Text);
        resetApplied.Command.Execute(null); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.False(empty.IsVisible); Assert.False(resetApplied.IsVisible);
        Assert.Single(vm.Documents);

        var previousMinimum = new Size(main.MinWidth, main.MinHeight);
        main.MinWidth = 640; main.MinHeight = 343; main.Width = 640; main.Height = 343; main.FontSize = 18;
        var tabs = (TabControl)main.FindName("Tabs");
        foreach (var name in new[] { "OutgoingTab", "MemoTab", "OrdersTab", "TripOrdersTab", "JournalTab" })
        {
            tabs.SelectedItem = main.FindName(name); WaitUntilIdle(vm);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            AssertSectionHeaders(main);
            Assert.True(search.ActualWidth >= 160, $"Search width in {name}: {search.ActualWidth}");
            Assert.Equal(1, Grid.GetRow((StackPanel)main.FindName("JournalRecordActions")));
            Assert.True(grid.ActualHeight >= 142);
            Capture(main, $"Main-640-large-font-{name}");
        }
        var outer = (ScrollViewer)main.FindName("MainScroll");
        Assert.True(outer.ScrollableHeight > 0);
        search.BringIntoView();
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        AssertInViewport(search, outer);
         var pagination = (Border)main.FindName("JournalPagination");
         outer.ScrollToBottom();
         main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
         var pageButtons = Descendants<Button>(pagination).ToArray();
         Assert.Equal(2, pageButtons.Length);
         Assert.All(pageButtons, button => AssertInViewport(button, outer));
        Assert.InRange(grid.ActualHeight, 142, 420);
        Capture(main, "Main-640x343-large-font");
        main.MinWidth = previousMinimum.Width; main.MinHeight = previousMinimum.Height;
        main.Width = 1360; main.Height = 780; main.FontSize = 14; outer.ScrollToTop();
    }

    private static void AssertSectionHeaders(MainWindow main)
    {
        var tabs = (TabControl)main.FindName("Tabs");
        Assert.False(TabAssist.GetIsOverflowing(tabs));
        var peers = UIElementAutomationPeer.CreatePeerForElement(tabs)!.GetChildren().OfType<TabItemAutomationPeer>().ToArray();
        Assert.Equal(8, peers.Length);
        var top = ((TabItem)tabs.Items[0]).TranslatePoint(new Point(), tabs).Y;
        foreach (TabItem tab in tabs.Items)
        {
            Assert.True(tab.IsVisible && tab.Focusable);
            Assert.Equal(tab.Header, tab.ToolTip);
            Assert.Equal(tab.Header, UIElementAutomationPeer.CreatePeerForElement(tab)!.GetName());
            Assert.Contains(peers, peer => peer.GetName() == (string)tab.Header && peer.GetPattern(PatternInterface.SelectionItem) is System.Windows.Automation.Provider.ISelectionItemProvider);
            var bounds = tab.TransformToAncestor(tabs).TransformBounds(new Rect(tab.RenderSize));
            Assert.InRange(Math.Abs(bounds.Top - top), 0, 1);
            Assert.InRange(bounds.Left, -1, tabs.ActualWidth);
            Assert.True(bounds.Right >= 0 && bounds.Right <= tabs.ActualWidth + 1,
                $"{tab.Name} ends at {bounds.Right:F1} of {tabs.ActualWidth:F1} DIP; " +
                string.Join(", ", tabs.Items.OfType<TabItem>().Select(t => $"{t.Name}={t.ActualWidth:F1}")));
            if (tab.Name is "StaffTab" or "HistoryTab")
            {
                Assert.InRange(tab.ActualWidth, 44, 48);
                Assert.Single(Descendants<PackIcon>(tab));
            }
            else
            {
                var label = Assert.Single(Descendants<TextBlock>(tab));
                Assert.Equal(main.FontSize, label.FontSize);
                var compact = tabs.ActualWidth < 800;
                var expected = compact ? tab.Name switch
                {
                    "MemoTab" => "Записки", "OrdersTab" => "Приказы", "TripOrdersTab" => "Поездки",
                    "JournalTab" when tabs.ActualWidth < 640 => "Вход.",
                    "OutgoingTab" when tabs.ActualWidth < 640 => "Исход.",
                    _ => (string)tab.Header
                } : (string)tab.Header;
                Assert.Equal(expected, label.Text);
                if (compact) Assert.True(label.ActualHeight < main.FontSize * 1.5, $"{label.Text} wraps in a narrow window.");
            }
        }
    }

    private static void VerifyServerSorting(MainWindow main)
    {
        var vm = (MainViewModel)main.DataContext;
        var grid = (DataGrid)main.FindName("DocumentsGrid");
        var tabs = (TabControl)main.FindName("Tabs");
        foreach (var section in new[] { "JournalTab", "OutgoingTab", "MemoTab", "OrdersTab", "TripOrdersTab" })
        {
            tabs.SelectedItem = main.FindName(section); WaitUntilIdle(vm);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(grid.CanUserSortColumns);
            Assert.Equal(vm.Sorts.Keys.Order(), grid.Columns.Where(c => c.CanUserSort).Select(c => c.SortMemberPath).Order());
            var copy = Assert.Single(grid.Columns.OfType<DataGridTemplateColumn>(), c => Equals(c.Header, "Общая копия"));
            Assert.Equal(Visibility.Visible, copy.Visibility); Assert.False(copy.CanUserSort);
            Assert.Equal(grid.Columns.Count - 1, copy.DisplayIndex);
             var copyPresenter = new ContentPresenter
             {
                 ContentTemplate = copy.CellTemplate,
                 Content = new DocumentRow(Guid.Empty, 1, 2026, default, null, "", "", "", "", "", false, 1)
                     { SharedCopyState = "attention" }
             };
             copyPresenter.Measure(new Size(165, 40));
             copyPresenter.Arrange(new Rect(0, 0, 165, 40));
             main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
             var copyCell = Descendants<TextBlock>(copyPresenter).Single();
             Assert.Equal("Требует внимания", copyCell.Text);
             Assert.Equal("Требует внимания", AutomationProperties.GetName(copyCell));
             var tooltip = Assert.IsType<ToolTip>(copyCell.ToolTip);
             tooltip.PlacementTarget = copyCell;
             tooltip.Measure(new Size(500, 60));
             main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
             Assert.Contains("Требует внимания (при последней записи", Assert.IsType<TextBlock>(tooltip.Content).Text);
            var number = grid.Columns.Single(c => c.SortMemberPath == "number");
            var title = grid.Columns.Single(c => c.SortMemberPath == "title");
            Assert.Equal(System.ComponentModel.ListSortDirection.Descending, number.SortDirection);
            var presenter = Descendants<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(grid).Single();
            var peer = UIElementAutomationPeer.CreatePeerForElement(presenter)!.GetChildren()
                .OfType<DataGridColumnHeaderItemAutomationPeer>().Single(p => p.GetName() == "№");
            var invoke = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
            invoke.Invoke(); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); WaitUntilIdle(vm);
            Assert.Equal("number", vm.AppliedFilter!.Sort); Assert.False(vm.AppliedFilter.Descending);
            Assert.Equal(System.ComponentModel.ListSortDirection.Ascending, number.SortDirection);
            Assert.Empty(grid.Items.SortDescriptions); Assert.False(vm.HasPendingFilters);
            var dialog = new SearchFiltersWindow(vm) { Owner = main };
            try
            {
                dialog.Show(); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var sort = Descendants<ComboBox>(dialog).Single(c => Equals(HintAssist.GetHint(c), "Сортировать по"));
                var direction = Descendants<CheckBox>(dialog).Single(c => Equals(c.Content, "По убыванию"));
                Assert.Equal("number", sort.SelectedValue); Assert.False(direction.IsChecked);
                sort.SelectedValue = "title"; direction.IsChecked = true;
                var search = vm.SearchCommand.ExecuteAsync(null); WaitUntilIdle(vm); search.GetAwaiter().GetResult();
                Assert.Equal(System.ComponentModel.ListSortDirection.Descending, title.SortDirection);
                Assert.Null(number.SortDirection); Assert.Empty(grid.Items.SortDescriptions);
                Assert.False(vm.HasPendingFilters);
                vm.Sort = "number"; // Unapplied filter-window changes must not change the active glyph.
                Assert.Equal(System.ComponentModel.ListSortDirection.Descending, title.SortDirection);
                Assert.Null(number.SortDirection); Assert.True(vm.HasPendingFilters);
            }
            finally { dialog.Close(); }
            vm.IsBusy = true;
            Assert.All(grid.Columns, c => Assert.False(c.CanUserSort));
            vm.IsBusy = false;
            var reset = vm.ResetCommand.ExecuteAsync(null); WaitUntilIdle(vm); reset.GetAwaiter().GetResult();
            Assert.Equal(System.ComponentModel.ListSortDirection.Descending, number.SortDirection); Assert.Null(title.SortDirection);
        }
        tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);
    }

    private static void VerifyCreateBasedOn(LocalJournal api, MainWindow main)
    {
        var employee = new EmployeeInfo(Guid.NewGuid(), "Отключённый сотрудник для создания на основе", false);
        var vm = (MainViewModel)main.DataContext;
        foreach (var kind in new[] { "incoming", "outgoing", "payment", "report", "order", "trip" })
        {
            var memo = kind is "payment" or "report";
            var source = new DocumentDetail
            {
                Id = Guid.NewGuid(), Number = 77, Version = 4, IsArchived = true,
                RegistrationDate = new(DateTime.Today.Year - 1, 1, 2), Title = kind == "payment" ? "" : "Основа новой карточки",
                Kind = Sections.From(kind), NomenclatureCode = kind == "outgoing" ? "07" : "",
                MemoType = memo ? kind : "", AuthorId = memo ? employee.Id : null,
                TransferredToId = memo ? employee.Id : null, PaymentRecipient = kind == "payment" ? "ООО Тест" : "",
                AmountKopecks = kind == "payment" ? 123 : null, DeveloperId = kind == "order" ? employee.Id : null,
                Employees = kind is "incoming" or "outgoing" ? [new(employee.Id, new(2020, 3, 4))] : [],
                Trips = kind == "trip" ? [new(employee.Id, City: "Тверь"), new(FullName: "Внешний сотрудник")] : []
            };
            var editor = new DocumentEditorViewModel(api, source, [employee], createBasedOn: true);
            var suggestion = vm.Work(() => editor.RegistrationSuggestionTask); WaitUntilIdle(vm); suggestion.GetAwaiter().GetResult();
            var window = new DocumentEditorWindow(editor) { Owner = main };
            try
            {
                window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Null(editor.Current); Assert.True(editor.IsNew); Assert.True(editor.CanEdit);
                Assert.Equal((source.IsOutgoing, source.IsMemo, source.IsOrder, source.IsTripOrder),
                    (editor.IsOutgoing, editor.IsMemo, editor.IsOrder, editor.IsTripOrder));
                Assert.Equal(DateTime.Today, editor.RegistrationDate); Assert.Empty(editor.Attachments);
                var warning = (TextBlock)window.FindName("BasedOnWarning");
                Assert.True(warning.IsVisible); Assert.Contains(employee.FullName, warning.Text);
                Assert.Equal(warning.Text, new TextBlockAutomationPeer(warning).GetName());
                Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(warning));
                if (source.IsMemo) Assert.Null(editor.Author);
                if (source.IsTripOrder)
                {
                    Assert.Equal(2, editor.Trips.Count); Assert.Empty(editor.Trips[0].EmployeeText);
                    Assert.Equal("Тверь", editor.Trips[0].City); Assert.Equal("Внешний сотрудник", editor.Trips[1].EmployeeText);
                }
            }
            finally { editor.IsDirty = false; window.Close(); }
        }
    }

    private static void VerifyTableStates(Window owner)
    {
        var grid = new DataGrid { ItemsSource = new[] { "Наведённая строка", "Выбранная строка" } };
        grid.Columns.Add(new DataGridTextColumn { Header = "Синтетические строки", Binding = new Binding("."), Width = new(1, DataGridLengthUnitType.Star) });
        var outside = new Button { Content = "Вне таблицы" };
        var panel = new DockPanel(); DockPanel.SetDock(outside, Dock.Bottom); panel.Children.Add(outside); panel.Children.Add(grid);
        var window = new Window { Owner = owner, Content = panel, Width = 600, Height = 280, Topmost = true, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        Assert.True(GetCursorPos(out var cursor));
        try
        {
            window.Show(); window.Activate();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var hover = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            var selected = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(1);
            grid.SelectedItem = grid.Items[1];
            grid.CurrentCell = new DataGridCellInfo(grid.Items[1], grid.Columns[0]);
            MouseButtonEventArgs At(object source, MouseButton button = MouseButton.Left) =>
                new(Mouse.PrimaryDevice, 0, button) { RoutedEvent = Control.MouseDoubleClickEvent, Source = source };
            var clickedCell = Descendants<DataGridCell>(hover).Single();
            var header = Descendants<System.Windows.Controls.Primitives.DataGridColumnHeader>(grid).First(h => h.Column == grid.Columns[0]);
            Assert.Same(grid.Items[0], Ui.ClickedRow<string>(grid, At(clickedCell)));
            Assert.Null(Ui.ClickedRow<string>(grid, At(header)));
            Assert.Null(Ui.ClickedRow<string>(grid, At(grid)));
            Assert.Null(Ui.ClickedRow<string>(grid, At(clickedCell, MouseButton.Right)));
            var cell = Descendants<DataGridCell>(selected).Single();
            Assert.True(cell.Focus());
            MovePointer(hover, clickedCell);
            Assert.False(hover.IsSelected);
            Assert.True(cell.IsKeyboardFocusWithin);
            Assert.Equal(new Thickness(2), cell.BorderThickness);
            Assert.Equal(window.FindResource("TableFocusBrush"), cell.BorderBrush);
            Assert.Equal(new Thickness(3, 0, 0, 0), selected.BorderThickness);
            Assert.Equal(cell.BorderBrush, selected.BorderBrush);
            var hoverBorder = (Border)hover.Template.FindName("DGR_Border", hover);
            var selectedBorder = (Border)selected.Template.FindName("DGR_Border", selected);
            Assert.Equal(window.FindResource("MaterialDesign.Brush.DataGrid.RowHoverBackground"), hoverBorder.Background);
            Assert.Equal(window.FindResource("MaterialDesign.Brush.DataGrid.Selected"), selectedBorder.Background);
            Assert.NotEqual(((SolidColorBrush)hoverBorder.Background).Color, ((SolidColorBrush)selectedBorder.Background).Color);
            Capture(window, "Table-hover-selected-focus");
            Assert.True(outside.Focus());
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(cell.IsKeyboardFocusWithin);
            Assert.Equal(Colors.Transparent, ((SolidColorBrush)cell.BorderBrush).Color);
            Assert.True(selected.IsSelected);
            Assert.Equal(window.FindResource("MaterialDesign.Brush.DataGrid.Selected"), selectedBorder.Background);
            MovePointer(selected, cell);
            Assert.Equal(window.FindResource("MaterialDesign.Brush.DataGrid.Selected"), selectedBorder.Background);
            Capture(window, "Table-inactive-selection");
        }
        finally { SetCursorPos(cursor.X, cursor.Y); window.Close(); }

        void MovePointer(DataGridRow row, DataGridCell target)
        {
            var start = outside.PointToScreen(new Point(outside.ActualWidth / 2, outside.ActualHeight / 2));
            Assert.True(SetCursorPos((int)start.X, (int)start.Y));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Mouse.Synchronize();
            var center = new Point(target.ActualWidth / 2, target.ActualHeight / 2);
            Assert.NotNull(target.InputHitTest(center));
            var point = target.PointToScreen(center);
            Assert.True(SetCursorPos((int)point.X, (int)point.Y));
            var frame = new DispatcherFrame();
            var deadline = DateTime.UtcNow.AddSeconds(2);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                Mouse.Synchronize();
                if (row.IsMouseOver || DateTime.UtcNow >= deadline) frame.Continue = false;
            };
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            if (!row.IsMouseOver)
            {
                var actual = GetCursorPos(out var position) ? $"{position.X},{position.Y}" : "unavailable";
                Assert.Fail($"Pointer did not reach row {row.GetIndex()}: target={point}, actual={actual}, " +
                    $"active={window.IsActive}, captured={Mouse.Captured}, directlyOver={Mouse.DirectlyOver}.");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);

    private void VerifySectionNavigation(MainWindow main)
    {
        var vm = (MainViewModel)main.DataContext;
        var tabs = (TabControl)main.FindName("Tabs");
        var search = (TextBox)main.FindName("SearchBox");
        var workspace = main.FindName("JournalWorkspace");
        main.Activate();
        Assert.Null(main.FindName("IncomingSection")); Assert.Null(main.FindName("OutgoingSection"));
        Assert.Contains(ApplicationCommands.Find.InputGestures.OfType<KeyGesture>(), g => g.Key == Key.F && g.Modifiers == ModifierKeys.Control);
        foreach (var name in new[] { "OutgoingTab", "MemoTab", "OrdersTab", "JournalTab", "MemoTab", "OutgoingTab",
            "OrdersTab", "MemoTab", "JournalTab", "OrdersTab", "OutgoingTab", "JournalTab",
            "TripOrdersTab", "OrdersTab", "TripOrdersTab", "MemoTab", "TripOrdersTab", "OutgoingTab", "TripOrdersTab", "JournalTab" })
        {
            vm.Text = "Неприменённый поиск"; vm.Sender = "Не переносить"; vm.Developer = "Не переносить"; vm.TripCity = "Не переносить";
            vm.Archive = "all"; vm.PageSize = 25; vm.SharedCopy = "attention";
            vm.SelectedDocument = vm.Documents.FirstOrDefault();
            var tab = (TabItem)main.FindName(name);
            var peer = UIElementAutomationPeer.CreatePeerForElement(tabs)!.GetChildren().OfType<TabItemAutomationPeer>().Single(p => p.GetName() == (string)tab.Header);
            var provider = Assert.IsAssignableFrom<System.Windows.Automation.Provider.ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem));
            provider.Select(); WaitUntilIdle(vm);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(provider.IsSelected); Assert.Same(tab, tabs.SelectedItem); Assert.Same(workspace, tab.Content);
            Assert.All(tabs.Items.OfType<TabItem>().Take(5).Where(t => t != tab), t => Assert.Null(t.Content));
            Assert.Equal(name == "MemoTab", vm.IsMemo); Assert.Equal(name == "OutgoingTab", vm.IsOutgoing);
            Assert.Equal(name == "OrdersTab", vm.IsOrder); Assert.Equal(vm.IsOrder, vm.AppliedFilter!.IsOrder);
            Assert.Equal(name == "TripOrdersTab", vm.IsTripOrder); Assert.Equal(vm.IsTripOrder, vm.AppliedFilter.IsTripOrder); Assert.Empty(vm.TripCity);
            Assert.Equal(vm.IsMemo, vm.AppliedFilter!.IsMemo); Assert.Equal(vm.IsOutgoing, vm.AppliedFilter.IsOutgoing);
            Assert.Empty(vm.Text); Assert.Empty(vm.Sender); Assert.Empty(vm.Developer); Assert.Equal("active", vm.Archive); Assert.Equal(50, vm.PageSize);
            Assert.Equal("all", vm.SharedCopy); Assert.Equal("all", vm.AppliedFilter.SharedCopy);
            Assert.False(vm.HasPendingFilters); Assert.Null(vm.SelectedDocument); Assert.Single(vm.Documents);
            Assert.Equal(vm.WindowTitle, main.Title);
            AssertSectionHeaders(main);
            var grid = (DataGrid)main.FindName("DocumentsGrid");
            var visibleColumns = grid.Columns.Where(c => c.Visibility == Visibility.Visible).ToArray();
            Assert.Equal(vm.IsTripOrder ? 12 : vm.IsOrder ? 8 : vm.IsMemo ? 12 : vm.IsOutgoing ? 10 : 11, visibleColumns.Length);
            Assert.Single(visibleColumns, c => Equals(c.Header, "Файлы"));
            Assert.All(visibleColumns, column => Assert.True(column.ActualWidth >= column.MinWidth));
            Assert.All(visibleColumns.OfType<DataGridTextColumn>().Where(c => c.Binding is Binding { Path.Path: "Title" or "Developer" or "Sender" or "Recipient" or "Executor" or "EmployeeNames" or "Author" or "TransferredTo" or "PaymentRecipient" }),
                column => Assert.True(column.Width.IsStar));
            var copy = Assert.Single(visibleColumns, c => Equals(c.Header, "Общая копия"));
            var gridScroll = Descendants<ScrollViewer>(grid).First();
            if (visibleColumns.Sum(c => c.ActualWidth) > grid.ActualWidth)
                Assert.True(gridScroll.ScrollableWidth > 0, $"{name}: horizontal scrolling is required.");
            grid.ScrollIntoView(vm.Documents[0], copy);
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            AssertInViewport((FrameworkElement)copy.GetCellContent(vm.Documents[0]), gridScroll);
            gridScroll.ScrollToLeftEnd();
            Capture(main, $"Main-readable-{name}");
            var filters = new SearchFiltersWindow(vm) { Owner = main };
            filters.Show(); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(((ComboBox)filters.FindName("SharedCopyFilter")).IsVisible);
            filters.Close();

            vm.Text = "Сохранить черновик";
            var applied = vm.AppliedFilter;
            vm.SelectedDocument = vm.Documents[0];
            var selected = vm.SelectedDocument;
            provider.Select();
            Assert.Same(applied, vm.AppliedFilter); Assert.Equal("Сохранить черновик", vm.Text);
            foreach (var secondary in new[] { "StaffTab", "HistoryTab" })
            {
                var auxiliary = (TabItem)main.FindName(secondary);
                tabs.SelectedItem = auxiliary;
                main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(auxiliary.Focus()); Assert.True(auxiliary.IsKeyboardFocused);
                Assert.Same(applied, vm.AppliedFilter); Assert.Same(selected, vm.SelectedDocument);
                ApplicationCommands.Find.Execute(null, main);
                WaitUntilIdle(vm); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Same(tab, tabs.SelectedItem); Assert.Same(workspace, tab.Content);
                Assert.Same(applied, vm.AppliedFilter); Assert.Same(selected, vm.SelectedDocument);
                Assert.Equal("Сохранить черновик", vm.Text); Assert.Equal(vm.Text, search.SelectedText);
                Assert.True(search.IsKeyboardFocusWithin);
            }
            var more = (Button)main.FindName("MoreDocumentActions");
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var menu = more.ContextMenu;
            Assert.Equal("Резервная копия…", menu.Items.OfType<MenuItem>().Last().Header);
             menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "История документа")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            WaitUntilIdle(vm); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Same(main.FindName("HistoryTab"), tabs.SelectedItem);
            Assert.Equal(selected.Id.ToString(), vm.AuditDocumentId);
            Assert.NotEmpty(vm.History); Assert.All(vm.History, row => Assert.Equal(selected.Id, row.DocumentId));
            ApplicationCommands.Find.Execute(null, main);
            WaitUntilIdle(vm); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Same(tab, tabs.SelectedItem); Assert.Same(applied, vm.AppliedFilter);
            Assert.True(search.IsKeyboardFocusWithin); Assert.Equal(vm.Text, search.SelectedText);
        }
        vm.Text = "";
        Assert.True(((TabItem)main.FindName("JournalTab")).Focus());
        foreach (var name in new[] { "OutgoingTab", "MemoTab", "OrdersTab", "TripOrdersTab", "CustomerOrdersTab", "StaffTab", "HistoryTab" })
        {
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Right)
                { RoutedEvent = Keyboard.KeyDownEvent });
            WaitUntilIdle(vm); main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var tab = (TabItem)main.FindName(name);
            Assert.Same(tab, tabs.SelectedItem); Assert.True(tab.IsKeyboardFocused, $"{name}: keyboard focus lost after section selection");
        }
        tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);
        output.WriteLine("Section navigation: all twenty journal transitions, UI Automation selection/names, auxiliary tabs, Ctrl+F focus/draft preservation and document history verified; backup menu retained.");
    }

    private void VerifyProjectAttachmentActions(LocalJournal api)
    {
        var card = new CustomerOrderWindow(api, null);
        try
        {
            var materials = (DataGrid)card.FindName("MaterialGrid");
            var container = new DataGridRow { Style = materials.RowStyle };
            foreach (var (state, canCopy, canDelete) in new[]
            {
                (ProjectAttachmentState.Local, true, true), (ProjectAttachmentState.Prepared, true, false),
                (ProjectAttachmentState.Published, true, true), (ProjectAttachmentState.DeletePending, false, true),
                (ProjectAttachmentState.Detached, false, false)
            })
            {
                var file = new CustomerOrderAttachmentInfo(Guid.NewGuid(), "проверка.bin", 0, null, state, null, "copy.bin", Guid.NewGuid());
                var row = new CustomerOrderWindow.MaterialRow(null, file);
                materials.ItemsSource = new[] { row };
                materials.SelectedItem = row;
                container.Item = container.DataContext = row;
                card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var menu = Assert.IsType<ContextMenu>(container.ContextMenu);
                menu.PlacementTarget = container;
                card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var location = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
                Assert.Equal("Открыть расположение файла", location.Header);
                Assert.Same(row, location.DataContext);
                Assert.Equal("Открыть файл", ((Button)card.FindName("OpenAction")).Content);
                 Assert.Equal(Visibility.Visible, ((MenuItem)card.FindName("DownloadAttachment")).Visibility);
                 Assert.Equal(Visibility.Visible, ((MenuItem)card.FindName("DateAttachment")).Visibility);
                 Assert.Equal(canCopy, ((MenuItem)card.FindName("CopyAttachment")).IsEnabled);
                 Assert.Equal(canDelete, ((MenuItem)card.FindName("DeleteAttachment")).IsEnabled);
                Assert.Contains(file.CopyStatus, row.Details);
            }
            var linked = new CustomerOrderWindow.MaterialRow(new(Guid.NewGuid(), false, 1, 2026, "", new(2026, 1, 1), "", "Документ", false), null);
            container.Item = container.DataContext = linked;
            card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Null(container.ContextMenu);
            output.WriteLine("Project attachment actions, status and row location menu verified in all five states.");
        }
        finally { card.Close(); }
    }

    private static void VerifyCustomerOrders(LocalJournal api, MainWindow main, Guid documentId)
    {
        var vm = (MainViewModel)main.DataContext;
        var tabs = (TabControl)main.FindName("Tabs");
        var documentFilter = vm.AppliedFilter;
        var orderTab = (TabItem)main.FindName("CustomerOrdersTab");
        var search = (TextBox)main.FindName("CustomerOrderSearch");
        var grid = (DataGrid)main.FindName("CustomerOrdersGrid");
        var actions = (StackPanel)main.FindName("ProjectRecordActions");
        var more = (Button)main.FindName("MoreProjectActions");
        Assert.Equal("Поиск проектов", AutomationProperties.GetName(search));
        Assert.Equal("Проекты", AutomationProperties.GetName(grid));
        tabs.SelectedItem = orderTab; WaitUntilIdle(vm);
        var originalWidth = main.Width;
        foreach (var (width, row) in new[] { (760d, 0), (650d, 1) })
        {
            var minWidth = main.MinWidth;
            main.MinWidth = width; main.Width = width;
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(row, Grid.GetRow(actions));
            Assert.True(search.ActualWidth >= 160);
            Assert.True(more.IsVisible && more.Focusable);
            Capture(main, row == 0 ? "Projects-toolbar" : "Projects-toolbar-compact");
            main.MinWidth = minWidth;
        }
        main.Width = originalWidth;
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Empty(grid.Items);
        Assert.False(ApplicationCommands.Open.CanExecute(null, grid));
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var menu = more.ContextMenu;
        Assert.True(menu.IsOpen);
        var menuItems = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(new[] { "Открыть проект", "Обновить" }, menuItems.Select(item => item.Header));
        Assert.Same(more, menuItems[0].CommandTarget);
        Assert.False(menuItems[0].IsEnabled);
        Assert.True(menuItems[1].IsEnabled);
        menu.IsOpen = false;
        var next = main.Dispatcher.InvokeAsync(() =>
        {
            var card = Application.Current.Windows.OfType<CustomerOrderWindow>().Single(w => w.IsVisible);
             var title = (TextBox)card.FindName("OrderTitle");
             var fields = (StackPanel)card.FindName("ProjectFields");
             var requisites = (Expander)card.FindName("ProjectRequisites");
            var mail = (DataGrid)card.FindName("MailGrid");
            try
            {
                Assert.Equal("Карточка проекта", card.Title);
                 Assert.Null(card.Order);
                 Assert.True(requisites.IsExpanded);
                Assert.False(((DockPanel)card.FindName("MaterialsPanel")).IsVisible);
                title.Text = "Синтетический проект";
                var materials = (DataGrid)card.FindName("MaterialGrid");
                var materialStatus = (TextBlock)card.FindName("MaterialStatus");
                var materialKind = (ComboBox)card.FindName("MaterialKind");
                var reload = (Button)card.FindName("ReloadAttachments");
                var add = (Button)card.FindName("AddAttachment");
                using (var db = new Db("Data Source=" + api.DatabasePath).CreateDbContext())
                {
                    db.Database.ExecuteSqlRaw("ALTER TABLE customer_order_attachments RENAME TO unavailable_project_attachments;");
                    try
                    {
                        Click(card, "Сохранить проект"); WaitFor(() => fields.IsEnabled);
                         Assert.NotNull(card.Order);
                         Assert.False(requisites.IsExpanded);
                        Assert.True(materials.IsVisible); Assert.Empty(materials.Items);
                        Assert.False(mail.IsVisible);
                        Assert.Contains("Не удалось загрузить файлы проекта.", materialStatus.Text);
                        Assert.True(reload.IsVisible && reload.IsEnabled);
                        Assert.False(add.IsEnabled);
                    }
                    finally { db.Database.ExecuteSqlRaw("ALTER TABLE unavailable_project_attachments RENAME TO customer_order_attachments;"); }
                }
                var saved = card.Order;
                reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); WaitFor(() => fields.IsEnabled);
                Assert.Equal(saved, card.Order);
                Assert.Equal(saved, Assert.Single(api.SearchCustomerOrders().GetAwaiter().GetResult().Items));
                Assert.False(reload.IsVisible);
                Assert.True(add.IsEnabled);
                Assert.Equal("Материалы проекта", AutomationProperties.GetName(materials));
                Assert.Empty(materials.Items);
                 Assert.Equal(Visibility.Collapsed, ((MenuItem)card.FindName("CopyAttachment")).Visibility);
                 Assert.Equal(Visibility.Collapsed, ((MenuItem)card.FindName("DeleteAttachment")).Visibility);
                 var (width, height) = (card.Width, card.Height);
                 card.Width = card.MinWidth;
                 card.Height = card.MinHeight;
                  ChangeExpansionAndWait(requisites, expanded: true);
                  var projectScroll = (ScrollViewer)card.FindName("ProjectScroll");
                 Assert.True(projectScroll.ScrollableHeight > 0);
                  projectScroll.ScrollToBottom();
                 card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                 AssertInViewport(add, projectScroll);
                 AssertInViewport((Button)card.FindName("ChooseDocumentAction"), projectScroll);
                 Assert.True(materials.ActualHeight > 70);
                  ChangeExpansionAndWait(requisites, expanded: false);
                 card.Width = width;
                 card.Height = height;
                 card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                 var previousSize = new Size(card.Width, card.Height);
                 card.Width = card.MinWidth; card.Height = card.MinHeight;
                 card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(0, Grid.GetRow(materialKind));
                var reset = (Button)card.FindName("ResetMaterials");
                Assert.True(reset.Focusable);
                AssertInViewport(reset, projectScroll);
                  AssertInViewport(materialKind, projectScroll);
                  AssertInViewport(materials, projectScroll);
                  Assert.True(materials.ActualHeight >= 142, $"Compact project table: {materials.ActualHeight:F0} DIP");
                 Capture(card, "Project-materials-compact");
                 requisites.IsExpanded = true;
                 card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                 Assert.True(title.IsVisible);
                 requisites.IsExpanded = false;
                 card.Width = previousSize.Width; card.Height = previousSize.Height;
                var materialSearch = (TextBox)card.FindName("MaterialSearch");
                Assert.Equal("Поиск по материалам", AutomationProperties.GetName(materialSearch));
                const string fileName = "СМЁТА 100%_.txt";
                var input = Path.Combine(Path.GetDirectoryName(api.DatabasePath)!, fileName);
                using (var file = new FileStream(input, FileMode.CreateNew)) file.WriteByte(42);
                var added = api.UploadProjectAttachment(card.Order.Id, input).GetAwaiter().GetResult();
                reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); WaitFor(() => fields.IsEnabled);
                var fileRow = Assert.IsType<CustomerOrderWindow.MaterialRow>(Assert.Single(materials.Items));
                Assert.Equal(added, fileRow.File);
                Assert.Null(fileRow.Date);
                materials.SelectedItem = fileRow;
                materialSearch.Text = "100__";
                Assert.Equal(fileRow, materials.SelectedItem);
                Click(card, "Найти");
                Assert.Empty(materials.Items);
                Assert.Null(materials.SelectedItem);
                 Assert.Equal(Visibility.Collapsed, ((MenuItem)card.FindName("DownloadAttachment")).Visibility);
                Assert.Contains("Материалы не найдены.", materialStatus.Text);
                reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); WaitFor(() => fields.IsEnabled);
                Assert.Empty(materials.Items);
                materialSearch.Text = "  мёта 100%_  ";
                PressKey(card, materialSearch, Key.Enter);
                Assert.Equal(fileRow, Assert.Single(materials.Items));
                materialKind.SelectedIndex = 1;
                Assert.Empty(materials.Items);
                materialKind.SelectedIndex = 2;
                Assert.Equal(fileRow, Assert.Single(materials.Items));
                 requisites.IsExpanded = true;
                 card.Width = card.MinWidth; card.Height = card.MinHeight;
                 Click(card, "Привязать документ…"); WaitFor(() => fields.IsEnabled);
                 Assert.True(mail.IsVisible); Assert.False(materials.IsVisible);
                 Assert.False(requisites.IsVisible);
                 Assert.True(mail.ActualHeight >= 142, $"Compact candidate table: {mail.ActualHeight:F0} DIP");
                var candidate = Assert.IsType<CustomerOrderDocumentRow>(Assert.Single(mail.Items));
                Assert.Equal(documentId, candidate.Id);
                mail.SelectedItem = candidate;
                var failed = card.ShowCandidates(true, new string('x', 501), 1);
                WaitFor(() => failed.IsCompleted);
                Assert.Equal(400, Assert.IsType<ApiError>(failed.Exception?.InnerException).Status);
                Assert.Empty(mail.Items);
                Assert.False(((Button)card.FindName("LinkAction")).IsEnabled);
                Assert.Empty(api.CustomerOrderDocuments(card.Order.Id).GetAwaiter().GetResult());
                Click(card, "Найти"); WaitFor(() => fields.IsEnabled);
                var stalePage = card.ShowCandidates(false, "", 2);
                WaitFor(() => stalePage.IsCompleted);
                stalePage.GetAwaiter().GetResult();
                Assert.Contains("Страница 1 из 1", ((TextBlock)card.FindName("Status")).Text);
                Assert.False(((Button)card.FindName("PreviousCandidatePage")).IsEnabled);
                Assert.False(((Button)card.FindName("NextCandidatePage")).IsEnabled);
                Assert.Equal(candidate, Assert.Single(mail.Items));
                mail.SelectedItem = candidate;
                 Click(card, "Привязать выбранный"); WaitFor(() => fields.IsEnabled);
                 Assert.True(materials.IsVisible); Assert.False(mail.IsVisible);
                 Assert.True(requisites.IsVisible && requisites.IsExpanded);
                 requisites.IsExpanded = false;
                 card.Width = previousSize.Width; card.Height = previousSize.Height;
                Assert.Equal("  мёта 100%_  ", materialSearch.Text);
                Assert.Equal(fileRow, Assert.Single(materials.Items));
                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(materialSearch.Text);
                Assert.Equal(0, materialKind.SelectedIndex);
                var docRow = Assert.Single(materials.Items.OfType<CustomerOrderWindow.MaterialRow>(), row => row.Document is not null);
                Assert.Equal(candidate, docRow.Document);
                Assert.Equal(candidate.RegistrationDate, docRow.Date);
                materials.SelectedItem = docRow;
                Assert.True(((Button)card.FindName("OpenAction")).IsVisible);
                Assert.Contains("2 из 2", ((TextBlock)card.FindName("MaterialsHeading")).Text);
                Assert.Equal("Отвязать документ…", ((MenuItem)card.FindName("UnlinkAction")).Header);
                Assert.Equal("Удалить файл…", ((MenuItem)card.FindName("DeleteAttachment")).Header);
                 Assert.Equal(Visibility.Collapsed, ((MenuItem)card.FindName("DateAttachment")).Visibility);
                Assert.Equal(candidate, Assert.Single(api.CustomerOrderDocuments(card.Order.Id).GetAwaiter().GetResult()));
                materialSearch.Text = candidate.Party.ToUpperInvariant();
                Click(card, "Найти");
                Assert.Equal(docRow, Assert.Single(materials.Items));
                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var chosenDate = candidate.RegistrationDate.AddDays(1);
                materials.SelectedItem = fileRow;
                EditDate(null, dialog =>
                {
                    Descendants<Calendar>(dialog).Single().SelectedDate = chosenDate.ToDateTime(TimeOnly.MinValue);
                    Click(dialog, "Сохранить");
                });
                var dated = Assert.IsType<CustomerOrderWindow.MaterialRow>(materials.SelectedItem).File!;
                Assert.Equal(chosenDate, dated.FileDate);
                var headers = Descendants<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(materials).Single();
                var dateHeader = UIElementAutomationPeer.CreatePeerForElement(headers)!.GetChildren()
                    .OfType<DataGridColumnHeaderItemAutomationPeer>().Single(p => p.GetName() == "Дата");
                var sort = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(dateHeader.GetPattern(PatternInterface.Invoke));
                var dateColumn = materials.Columns.Single(c => Equals(c.Header, "Дата"));
                sort.Invoke();
                WaitFor(() => dateColumn.SortDirection == System.ComponentModel.ListSortDirection.Ascending);
                Assert.Equal(docRow, materials.Items[0]);
                Assert.Equal(chosenDate, Assert.IsType<CustomerOrderWindow.MaterialRow>(materials.Items[1]).Date);
                sort.Invoke();
                WaitFor(() => dateColumn.SortDirection == System.ComponentModel.ListSortDirection.Descending);
                Assert.Equal(chosenDate, Assert.IsType<CustomerOrderWindow.MaterialRow>(materials.Items[0]).Date);

                EditDate(chosenDate, dialog =>
                {
                    Click(dialog, "Очистить");
                    Assert.Null(dialog.FileDate);
                    var cancel = Descendants<Button>(dialog).Single(button => button.IsCancel);
                    var cancelAction = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(
                        new ButtonAutomationPeer(cancel).GetPattern(PatternInterface.Invoke));
                    cancelAction.Invoke();
                    WaitFor(() => !dialog.IsVisible);
                });
                Assert.Equal(dated, Assert.Single(api.ProjectAttachments(card.Order.Id).GetAwaiter().GetResult()));
                EditDate(chosenDate, dialog =>
                {
                    Click(dialog, "Очистить");
                    Click(dialog, "Сохранить");
                });
                var cleared = Assert.IsType<CustomerOrderWindow.MaterialRow>(materials.SelectedItem).File!;
                Assert.Null(cleared.FileDate);
                Assert.NotEqual(dated.Revision, cleared.Revision);
                Assert.Equal(System.ComponentModel.ListSortDirection.Descending, dateColumn.SortDirection);

                Click(card, "Привязать документ…"); WaitFor(() => fields.IsEnabled);
                api.UnlinkCustomerOrderDocument(card.Order.Id, candidate.Id).GetAwaiter().GetResult();
                Click(card, "К материалам проекта"); WaitFor(() => fields.IsEnabled);
                Assert.Equal(cleared, Assert.IsType<CustomerOrderWindow.MaterialRow>(Assert.Single(materials.Items)).File);

                void EditDate(DateOnly? expected, Action<ProjectAttachmentDateWindow> edit)
                {
                    var action = card.Dispatcher.InvokeAsync(() =>
                    {
                        var dialog = Application.Current.Windows.OfType<ProjectAttachmentDateWindow>().Single(w => w.IsVisible);
                        try { Assert.Equal(expected, dialog.FileDate); edit(dialog); }
                        finally { if (dialog.IsVisible) dialog.Close(); }
                    }, DispatcherPriority.ApplicationIdle);
                     ClickMaterialMenu("Дата файла…"); action.Task.GetAwaiter().GetResult(); WaitFor(() => fields.IsEnabled);
                 }

                 void ClickMaterialMenu(string header)
                 {
                     var moreMaterialActions = (Button)card.FindName("MoreMaterialActions");
                     moreMaterialActions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                     var popup = moreMaterialActions.ContextMenu;
                     Assert.True(popup.IsOpen);
                     var action = popup.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
                     Assert.True(action.IsVisible && action.IsEnabled && action.Focusable);
                     popup.IsOpen = false;
                     action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                 }
            }
            finally { if (card.Order is null) title.Clear(); card.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        ApplicationCommands.New.Execute(null, main);
        next.Task.GetAwaiter().GetResult(); WaitUntilIdle(vm);
        var first = Assert.IsType<CustomerOrderInfo>(Assert.Single(grid.Items));
        Assert.Equal(first, grid.SelectedItem);
        Assert.True(ApplicationCommands.Open.CanExecute(null, grid));
        search.Text = "Синтетический";
        ApplicationCommands.Find.Execute(null, main);
        Assert.Same(orderTab, tabs.SelectedItem); Assert.Equal(search.Text, search.SelectedText);
        PressKey(main, search, Key.Enter); WaitUntilIdle(vm);
        Assert.Equal(first, Assert.Single(grid.Items));
        search.Text = "Неприменённый поиск";
        var second = api.SaveCustomerOrder(null, 0, new("Синтетический второй", "", "", "")).GetAwaiter().GetResult();
        api.SaveCustomerOrder(null, 0, new("Вне выборки", "", "", "")).GetAwaiter().GetResult();
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.True(menuItems[0].IsEnabled);
        ((System.Windows.Automation.Provider.IInvokeProvider)new MenuItemAutomationPeer(menuItems[1]).GetPattern(PatternInterface.Invoke)!).Invoke();
        WaitFor(() => grid.Items.Count == 2); WaitUntilIdle(vm);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), grid.Items.OfType<CustomerOrderInfo>().Select(o => o.Id).Order());
        Assert.Equal(first, grid.SelectedItem); Assert.Equal("Неприменённый поиск", search.Text);
        PressKey(main, search, Key.F5); WaitUntilIdle(vm);
        Assert.Equal(2, grid.Items.Count);
        search.Text = "мёта 100%_";
        PressKey(main, search, Key.Enter); WaitUntilIdle(vm);
        Assert.Equal(first, Assert.Single(grid.Items));
        Assert.Same(documentFilter, vm.AppliedFilter);
        tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);

        static void Click(Window window, string caption) => Descendants<Button>(window).Single(b => b.IsVisible && Equals(b.Content, caption))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void PressKey(Window window, FrameworkElement target, Key key)
    {
        window.Activate();
        Assert.True(target.Focus());
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, key)
            { RoutedEvent = Keyboard.KeyDownEvent });
    }

    private static void VerifyOutgoingWindows(LocalJournal api, MainWindow main)
    {
        var saved = api.Save(null, new() { Kind = JournalKind.Outgoing, NomenclatureCode = "06", Recipient = "Синтетический адресат", Executor = "Синтетический исполнитель" }).GetAwaiter().GetResult();
        var vm = (MainViewModel)main.DataContext;
        var tabs = (TabControl)main.FindName("Tabs");
        tabs.SelectedItem = main.FindName("OutgoingTab"); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Equal("Журнал исходящих документов", main.Title); Assert.Equal(saved.Id, Assert.Single(vm.Documents).Id);
        Assert.Equal(Visibility.Visible, ((DataGridColumn)main.FindName("RecipientColumn")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("SenderColumn")).Visibility);
        Assert.Equal("Тема", ((DataGridColumn)main.FindName("TitleColumn")).Header);
        var editor = new DocumentEditorViewModel(api, saved, []);
        var card = new DocumentEditorWindow(editor) { Owner = main };
        var correction = new RegistrationCorrectionWindow(api, saved) { Owner = main };
        var preview = new PdfSuggestionsWindow(new("Синтетический текст", "Локально", new("Отправитель бланка", "Тема", new(2025, 1, 1), "99"), "Проверка"), editor) { Owner = main };
        var filters = new SearchFiltersWindow(vm) { Owner = main };
        foreach (var window in new Window[] { card, correction, preview, filters })
        {
            window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.NotNull(window.Content);
        }
        Assert.True(((TextBox)card.FindName("RecipientBox")).IsVisible);
        Assert.True(((ComboBox)card.FindName("ExecutorBox")).IsVisible);
        Assert.Equal("06", ((ComboBox)card.FindName("NomenclatureCodePicker")).SelectedItem);
        Assert.False(((ComboBox)card.FindName("NomenclatureCodePicker")).IsEnabled);
        Assert.Equal(Registration.Codes, ((ComboBox)correction.FindName("Code")).ItemsSource);
        Assert.Equal("06", ((ComboBox)correction.FindName("Code")).SelectedItem);
        Assert.Empty(((TextBox)preview.FindName("SenderValue")).Text);
        Assert.Contains("Кому", ((Label)preview.FindName("PartyLabel")).Content.ToString());
        Assert.Equal(Visibility.Collapsed, ((StackPanel)preview.FindName("IncomingFields")).Visibility);
        Assert.Empty(((TextBox)preview.FindName("DateValue")).Text); Assert.Empty(((TextBox)preview.FindName("NumberValue")).Text);
        foreach (var window in new Window[] { card, correction, preview, filters }) window.Close();
        tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Equal("Журнал входящих документов", main.Title);
        Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("RecipientColumn")).Visibility);
    }

    private static void VerifyMemoWindows(LocalJournal api, MainWindow main)
    {
        api.SaveEmployee(null, new("Автор записки UI", true)).GetAwaiter().GetResult();
        var staff = api.Employees().GetAwaiter().GetResult(); var author = staff.Single(e => e.FullName == "Автор записки UI");
        var saved = api.Save(null, new()
        {
            Kind = JournalKind.Memo, MemoType = "payment", AuthorId = author.Id, PaymentRecipient = "ООО А; ИП Б", AmountKopecks = 12345
        }).GetAwaiter().GetResult();
        var vm = (MainViewModel)main.DataContext; var tabs = (TabControl)main.FindName("Tabs");
        tabs.SelectedItem = main.FindName("MemoTab"); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.True(vm.IsMemo); Assert.Equal(saved.Id, Assert.Single(vm.Documents).Id);
        Assert.Same(main.FindName("JournalWorkspace"), ((TabItem)main.FindName("MemoTab")).Content);
        Assert.Equal(Visibility.Visible, ((DataGridColumn)main.FindName("AmountColumn")).Visibility);
        vm.SelectedDocument = vm.Documents[0];
        var preview = (FrameworkElement)main.FindName("QuickPreviewBody");
        ((Button)main.FindName("PreviewAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(() => preview.DataContext is not null);
        Assert.Contains(Descendants<TextBlock>(preview), block => block.Text == Memo.TypeName(saved.MemoType));
        Assert.Contains(Descendants<TextBlock>(preview), block => block.Text.Contains("Сумма, руб.: 123,45") && block.Text.Contains(saved.PaymentRecipient));
        ((Button)main.FindName("CloseQuickPreviewAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("EmployeesColumn")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("SenderColumn")).Visibility);
        Assert.True(((TabItem)main.FindName("JournalTab")).IsVisible);
        var editor = new DocumentEditorViewModel(api, saved, staff);
        var card = new DocumentEditorWindow(editor) { Owner = main, Width = 640, Height = 480 };
        var filters = new SearchFiltersWindow(vm) { Owner = main };
        var correction = new RegistrationCorrectionWindow(api, saved) { Owner = main };
        void SaveEditor()
        {
            var save = vm.Work(() => editor.SaveCommand.ExecuteAsync(null)); WaitUntilIdle(vm); save.GetAwaiter().GetResult();
            Assert.False(editor.IsDirty);
        }
        try
        {
            card.Show(); card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(((ComboBox)card.FindName("MemoAuthorPicker")).IsVisible);
            Assert.Equal(author.Id, ((EmployeeInfo)((ComboBox)card.FindName("MemoAuthorPicker")).SelectedItem).Id);
            var amount = (TextBox)card.FindName("AmountBox");
            Assert.True(amount.IsVisible); Assert.Equal("123,45", amount.Text);
            amount.Text = "";
            ApplicationCommands.Save.Execute(null, card);
            card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(nameof(editor.AmountText), editor.ErrorField);
            Assert.True(amount.IsKeyboardFocusWithin);
            amount.Text = "123,45";
            Assert.False(((TextBlock)card.FindName("FormNotice")).IsVisible);
            Assert.False(((TextBox)card.FindName("TitleBox")).IsVisible); Assert.False(((Button)card.FindName("PdfSuggestionsAction")).IsVisible);
            var documentTabs = (TabControl)card.FindName("DocumentTabs"); documentTabs.SelectedItem = card.FindName("AssignmentsTab");
            card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.DoesNotContain(Descendants<DatePicker>(card), date => date.IsVisible);
            var transfer = (ComboBox)card.FindName("MemoTransferPicker"); Assert.True(transfer.IsEditable);
            transfer.SelectedItem = author; card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(author.FullName, editor.TransferredToText); SaveEditor();
            Assert.Equal(author.Id, api.GetDocument(saved.Id).GetAwaiter().GetResult().TransferredToId);
            VerifyMemoReopening(api, api.GetDocument(saved.Id).GetAwaiter().GetResult(), staff, main);
            var editable = (TextBox)transfer.Template.FindName("PART_EditableTextBox", transfer);
            editable.Text = "Канцелярия / вручную"; card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal("Канцелярия / вручную", editor.TransferredToText); SaveEditor();
            var loaded = api.GetDocument(saved.Id).GetAwaiter().GetResult(); Assert.Null(loaded.TransferredToId); Assert.Equal("Канцелярия / вручную", loaded.TransferredTo);
            VerifyMemoReopening(api, loaded, staff, main);
            editable.Text = ""; card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); SaveEditor();
            Assert.Empty(api.GetDocument(saved.Id).GetAwaiter().GetResult().TransferredTo);
            documentTabs.SelectedIndex = 0;
            ((ComboBox)card.FindName("MemoTypePicker")).SelectedValue = "report"; editor.Title = "Тема UI";
            card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(((TextBox)card.FindName("TitleBox")).IsVisible); Assert.False(((TextBox)card.FindName("AmountBox")).IsVisible); SaveEditor();
            Assert.Null(api.GetDocument(saved.Id).GetAwaiter().GetResult().AmountKopecks);
            Assert.Empty(editor.AmountText); Assert.Empty(editor.PaymentRecipient);
            Assert.Equal("Тема *", HintAssist.GetHint((TextBox)card.FindName("TitleBox")));
            filters.Show(); correction.Show(); card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(((StackPanel)filters.FindName("MemoFilters")).IsVisible);
            Assert.DoesNotContain(Descendants<DatePicker>(filters), date => date.IsVisible && HintAssist.GetHint(date)?.ToString()?.StartsWith("Передача") == true);
            Assert.False(((StackPanel)correction.FindName("CodeFields")).IsVisible);
            editor.IsBusy = true; card.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(((ComboBox)card.FindName("MemoAuthorPicker")).IsEnabled); Assert.False(transfer.IsEnabled);
            editor.IsBusy = false;
        }
        finally
        {
            editor.IsDirty = false; editor.IsBusy = false; correction.Close(); filters.Close(); card.Close();
            tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);
        }
        Assert.False(vm.IsMemo); Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("AmountColumn")).Visibility);
        Assert.Same(main.FindName("JournalWorkspace"), ((TabItem)main.FindName("JournalTab")).Content);
    }

    private static void VerifyOrderWindows(LocalJournal api, MainWindow main)
    {
        var staff = api.Employees().GetAwaiter().GetResult(); var developer = staff.First(e => e.IsActive);
        var saved = api.Save(null, new() { Kind = JournalKind.Order, Title = "Приказ UI", DeveloperId = developer.Id }).GetAwaiter().GetResult();
        var vm = (MainViewModel)main.DataContext; var tabs = (TabControl)main.FindName("Tabs");
        tabs.SelectedItem = main.FindName("OrdersTab"); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.True(vm.IsOrder); Assert.False(vm.IsMail); Assert.Equal(saved.Id, Assert.Single(vm.Documents).Id);
        Assert.Equal("Журнал приказов организации", main.Title);
        Assert.Equal(Visibility.Visible, ((DataGridColumn)main.FindName("DeveloperColumn")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("EmployeesColumn")).Visibility);
        var editor = new DocumentEditorViewModel(api, saved, staff);
        var card = new DocumentEditorWindow(editor) { Owner = main, Width = 640, Height = 480 };
        var filters = new SearchFiltersWindow(vm) { Owner = main };
        var correction = new RegistrationCorrectionWindow(api, saved) { Owner = main };
        try
        {
            card.Show(); filters.Show(); correction.Show();
            main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(editor.IsDirty);
            Assert.True(((StackPanel)card.FindName("OrderFields")).IsVisible);
            Assert.False(((StackPanel)card.FindName("MemoFields")).IsVisible);
            Assert.False(((TabItem)card.FindName("AssignmentsTab")).IsVisible);
            Assert.False(((Button)card.FindName("PdfSuggestionsAction")).IsVisible);
            Assert.Equal("Тема приказа", HintAssist.GetHint((TextBox)card.FindName("TitleBox")));
            Assert.True(((TextBox)filters.FindName("OrderDeveloperFilter")).IsVisible);
            Assert.False(((StackPanel)filters.FindName("MemoFilters")).IsVisible);
            Assert.False(((StackPanel)correction.FindName("CodeFields")).IsVisible);
            var picker = (ComboBox)card.FindName("OrderDeveloperPicker");
            Assert.True(picker.IsEditable); Assert.Equal(developer.Id, ((EmployeeInfo)picker.SelectedItem).Id);
            var text = (TextBox)picker.Template.FindName("PART_EditableTextBox", picker);
            text.Text = "Разработчик вне справочника"; main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var save = vm.Work(() => editor.SaveCommand.ExecuteAsync(null)); WaitUntilIdle(vm); save.GetAwaiter().GetResult();
            var loaded = api.GetDocument(saved.Id).GetAwaiter().GetResult();
            Assert.Null(loaded.DeveloperId); Assert.Equal(text.Text, loaded.Developer);
            Assert.Null(picker.SelectedItem);
            picker.SelectedItem = developer; main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            save = vm.Work(() => editor.SaveCommand.ExecuteAsync(null)); WaitUntilIdle(vm); save.GetAwaiter().GetResult();
            loaded = api.GetDocument(saved.Id).GetAwaiter().GetResult();
            Assert.Equal(developer.Id, loaded.DeveloperId); Assert.Empty(loaded.Developer);
            editor.IsBusy = true; main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(picker.IsEnabled);
        }
        finally
        {
            editor.IsBusy = false; editor.IsDirty = false; correction.Close(); filters.Close(); card.Close();
            tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);
        }
    }

    private static void VerifyTripOrderWindows(LocalJournal api, MainWindow main)
    {
        var staff = api.Employees().GetAwaiter().GetResult(); var employee = staff.First(e => e.IsActive);
        var saved = api.Save(null, new() { Kind = JournalKind.TripOrder, Title = TripOrder.DefaultTitle, Trips = [new(employee.Id, City: "Тверь")] }).GetAwaiter().GetResult();
        var vm = (MainViewModel)main.DataContext; var tabs = (TabControl)main.FindName("Tabs");
        tabs.SelectedItem = main.FindName("TripOrdersTab"); WaitUntilIdle(vm);
        main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.True(vm.IsTripOrder); Assert.False(vm.IsOrder); Assert.False(vm.IsMail); Assert.Equal(saved.Id, Assert.Single(vm.Documents).Id);
        Assert.Equal("Журнал приказов о командировках", main.Title);
        Assert.Equal(Visibility.Visible, ((DataGridColumn)main.FindName("TripEmployeeColumn")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((DataGridColumn)main.FindName("DeveloperColumn")).Visibility);
        var editor = new DocumentEditorViewModel(api, saved, staff);
        var card = new DocumentEditorWindow(editor) { Owner = main, Width = 640, Height = 480 };
        var filters = new SearchFiltersWindow(vm) { Owner = main };
        var correction = new RegistrationCorrectionWindow(api, saved) { Owner = main };
        void Pump() => main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        void SaveEditor()
        {
            var save = vm.Work(() => editor.SaveCommand.ExecuteAsync(null)); WaitUntilIdle(vm); save.GetAwaiter().GetResult();
            Assert.False(editor.IsDirty);
        }
        ComboBox Picker() => Descendants<ComboBox>((ItemsControl)card.FindName("Trips")).Single();
        try
        {
            card.Show(); filters.Show(); correction.Show(); Pump();
            Assert.Equal("Дата приказа *", ((Label)card.FindName("RegistrationDateLabel")).Content);
            Assert.Equal("-л", ((TextBlock)card.FindName("RegistrationSuffix")).Text);
            Assert.False(((StackPanel)card.FindName("OrderFields")).IsVisible);
            Assert.False(((TabItem)card.FindName("AssignmentsTab")).IsVisible);
            Assert.False(((Button)card.FindName("PdfSuggestionsAction")).IsVisible);
            Assert.Equal("Название приказа", HintAssist.GetHint((TextBox)card.FindName("TitleBox")));
            Assert.True(((StackPanel)filters.FindName("TripFilters")).IsVisible);
            Assert.False(((TextBox)filters.FindName("OrderDeveloperFilter")).IsVisible);
            Assert.False(((StackPanel)correction.FindName("CodeFields")).IsVisible);
            ((TabControl)card.FindName("DocumentTabs")).SelectedItem = card.FindName("TripsTab"); Pump();
            var picker = Picker(); Assert.True(picker.IsEditable); Assert.True(picker.IsVisible);
            Assert.Equal(employee.Id, ((EmployeeInfo)picker.SelectedItem).Id);
            var scroll = (ScrollViewer)card.FindName("TripsScroll");
             Assert.Equal(0, scroll.ScrollableWidth, 1); Assert.True(picker.Focusable);
             var organization = Descendants<TextBox>(scroll).Single(box => Equals(HintAssist.GetHint(box), "Организация"));
             organization.BringIntoView(); Pump();
             AssertInViewport(organization, scroll);
            var input = (TextBox)picker.Template.FindName("PART_EditableTextBox", picker);
            input.Text = "Вне справочника"; Pump(); Assert.Equal(input.Text, editor.Trips[0].EmployeeText);
            SaveEditor(); Pump();
            Assert.Null(editor.Current!.Trips[0].EmployeeId); Assert.Equal("Вне справочника", editor.Current.Trips[0].FullName);
            picker = Picker(); Assert.Null(picker.SelectedItem);
            picker.SelectedItem = employee; Pump(); SaveEditor(); Pump();
            Assert.Equal(employee.Id, editor.Current!.Trips[0].EmployeeId);
            ((Button)card.FindName("AddTripAction")).Command.Execute(null); Pump();
            Assert.Equal(2, editor.Trips.Count);
            editor.RemoveTripCommand.Execute(editor.Trips[1]); SaveEditor(); Pump();
            editor.IsBusy = true; Pump();
            Assert.False(Picker().IsEnabled); Assert.False(((Button)card.FindName("AddTripAction")).IsEnabled);
            Capture(card, "Editor-trip-orders");
            Capture(main, "Main-trip-orders");
        }
        finally
        {
            editor.IsBusy = false; editor.IsDirty = false; correction.Close(); filters.Close(); card.Close();
            tabs.SelectedItem = main.FindName("JournalTab"); WaitUntilIdle(vm);
        }
    }

    private static void VerifyMemoReopening(LocalJournal api, DocumentDetail saved, IEnumerable<EmployeeInfo> staff, Window owner)
    {
        foreach (var document in new DocumentDetail?[] { null, saved, new()
        {
            Id = saved.Id, Kind = JournalKind.Memo, MemoType = saved.MemoType, AuthorId = saved.AuthorId,
            TransferredToId = saved.TransferredToId, TransferredTo = saved.TransferredTo,
            PaymentRecipient = saved.PaymentRecipient, AmountKopecks = saved.AmountKopecks,
            RegistrationDate = saved.RegistrationDate, Year = saved.Year, Number = saved.Number, Version = saved.Version, IsArchived = true
        } })
        {
            var model = new DocumentEditorViewModel(api, document, staff, JournalKind.Memo);
            var window = new DocumentEditorWindow(model) { Owner = owner };
            try
            {
                window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.False(model.IsDirty);
                Assert.Equal("payment", ((ComboBox)window.FindName("MemoTypePicker")).SelectedValue);
                ((TabControl)window.FindName("DocumentTabs")).SelectedItem = window.FindName("AssignmentsTab");
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var transfer = (ComboBox)window.FindName("MemoTransferPicker");
                Assert.Equal(model.TransferredToText, transfer.Text);
                Assert.Equal(document?.TransferredToId, (transfer.SelectedItem as EmployeeInfo)?.Id);
                Assert.Equal(document?.IsArchived != true, transfer.IsEnabled);
                Assert.False(model.IsDirty);
            }
            finally { model.IsDirty = false; window.Close(); }
        }
    }

    private static void VerifyCompactDialogs(IEnumerable<Window> windows)
    {
        foreach (var window in windows)
        {
            var minimum = new Size(window.MinWidth, window.MinHeight);
            window.MinWidth = 400; window.MinHeight = 343; window.Width = 400; window.Height = 343;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var scroll = Descendants<ScrollViewer>(window).First(s => s.Content is StackPanel);
            Assert.True(scroll.ViewportHeight >= 60);
            foreach (var field in ((Panel)scroll.Content).Children.OfType<FrameworkElement>())
            {
                if (field.Visibility != Visibility.Visible || field.ActualHeight > scroll.ViewportHeight) continue;
                field.BringIntoView();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                AssertInViewport(field, scroll);
            }
            var buttons = Descendants<Button>(window).Where(b => b.IsCancel || Equals(b.Content, "Сохранить") || b.Name == "Save").ToArray();
            Assert.Equal(2, buttons.Length); Assert.All(buttons, b => Assert.True(b.IsVisible && b.Focusable));
            var root = (FrameworkElement)window.Content;
            Assert.All(buttons, b => Assert.True(new Rect(root.RenderSize).Contains(b.TransformToAncestor(root).TransformBounds(new Rect(b.RenderSize)))));
            Capture(window, window.GetType().Name + "-compact");
            window.MinWidth = minimum.Width; window.MinHeight = minimum.Height;
        }
    }

    private static void VerifySharedCopyDisclosure(LocalJournal api, DocumentDetail document, Window owner)
    {
        var editor = new DocumentEditorViewModel(api, document, []);
        var window = new DocumentEditorWindow(editor) { Owner = owner, Width = 640, Height = 480 };
        window.Show();
        try
        {
            var local = (TextBlock)window.FindName("LocalSaveStatus");
            AssertLocalStatus("Сохранено локально");
            editor.Title += " — правка UI";
            AssertLocalStatus("Есть несохранённые изменения");
            editor.IsBusy = true;
            AssertLocalStatus("Выполняется операция — редактирование заблокировано");
            editor.IsBusy = false;
            AssertLocalStatus("Есть несохранённые изменения");
            editor.IsDirty = false;
            AssertLocalStatus("Сохранено локально");
            ((TabControl)window.FindName("DocumentTabs")).SelectedItem = window.FindName("FilesTab");
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var details = (Expander)window.FindName("SharedCopyDetails");
            var status = (TextBox)window.FindName("SharedCopyStatus");
            Assert.True(status.IsReadOnly);
            var files = (Grid)window.FindName("FilesPane");
            var copyAction = (Button)window.FindName("SharedCopyAction");
            Assert.False(details.IsExpanded);
            Assert.Contains("не подтверждена", details.Header.ToString());
            Assert.Contains("сохранена локально", status.Text);
            Assert.Equal(details.Header, new ExpanderAutomationPeer(details).GetName());
            var copied = new SharedCopyInfo(@"D:\Synthetic\2025\1", true, 1, 1, null, DateTimeOffset.UtcNow);
            editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version, SharedCopy = copied });
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Contains("копирование завершено", details.Header.ToString());
            Assert.False(details.IsExpanded);
            CheckDisclosure(true, () => editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version,
                SharedCopy = copied with { FolderReady = false, LastError = "Синтетическая ошибка доступа" } }));
            Assert.Contains("копия не завершена", details.Header.ToString());
            Assert.Contains("Синтетическая ошибка доступа", status.Text);
            Assert.True(copyAction.IsEnabled);
            AssertInViewport(copyAction, files);
            var header = Descendants<TextBlock>(details).Single(t => t.Text == details.Header.ToString());
            Assert.Equal(window.FindResource("DangerBrush"), header.Foreground);
            AssertLocalStatus("Сохранено локально");
            CheckDisclosure(false, () => editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version, SharedCopy = copied }));
            Assert.Contains("копирование завершено", details.Header.ToString());
            CheckDisclosure(true, () => editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version,
                SharedCopy = new SharedCopyInfo(@"D:\Synthetic\2025\1", true, 0, 1, "Синтетическая ошибка", DateTimeOffset.UtcNow)
                { RegistrationMismatch = true, MoveTargetFolder = @"D:\Synthetic\2026\2" } }));
            Assert.True(details.IsExpanded); Assert.Contains("остановлено", details.Header.ToString());
            Assert.Contains(@"D:\Synthetic\2025\1", status.Text); Assert.Contains(@"D:\Synthetic\2026\2", status.Text);
            var move = (Button)window.FindName("MoveFolderAction");
            Assert.True(move.IsEnabled); Assert.False(((Button)window.FindName("SharedCopyAction")).IsEnabled);
            var scroll = (ScrollViewer)window.FindName("FileDetailsScroll");
            move.BringIntoView(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            AssertInViewport(move, files); Assert.True(move.Focus());
            CheckDisclosure(false, () => Assert.IsAssignableFrom<System.Windows.Automation.Provider.IExpandCollapseProvider>(
                new ExpanderAutomationPeer(details).GetPattern(PatternInterface.ExpandCollapse)).Collapse());
            Assert.Contains("остановлено", details.Header.ToString());
            Capture(window, "Editor-copy-attention");
            editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version,
                SharedCopy = copied with { MovePending = true, MoveTargetFolder = @"D:\Synthetic\2026\2", MoveError = "Синтетическая ошибка переноса" } });
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Contains("перенос требует повтора", details.Header.ToString());
            Assert.Contains("остановлено", details.Header.ToString());
            Assert.Contains("Синтетическая ошибка переноса", status.Text);
            Assert.False(copyAction.IsEnabled); Assert.True(move.IsEnabled);
            Assert.Equal(details.Header, new ExpanderAutomationPeer(details).GetName());

            var attachmentDetails = (TextBox)window.FindName("SelectedAttachmentDetails");
            Assert.False(attachmentDetails.IsVisible);
            var localFile = new AttachmentInfo(Guid.NewGuid(), "Пример.pdf", 4096, DateTimeOffset.UtcNow)
                { CopyStatus = "Ошибка — повторите копирование", CopyError = new string('Ж', 1000) };
            editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version,
                SharedCopy = copied with { Copied = 0, LastError = "Не удалось скопировать файл" }, Attachments = [localFile] });
            CheckDisclosure(false, () => details.IsExpanded = false);
            ((DataGrid)window.FindName("AttachmentsGrid")).SelectedItem = localFile;
            attachmentDetails.BringIntoView(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(attachmentDetails.IsReadOnly);
            Assert.Contains(localFile.FileName, attachmentDetails.Text);
            Assert.Contains(localFile.CopyError, attachmentDetails.Text);
            Assert.Contains(copied.Folder, attachmentDetails.Text);
             AssertInViewport(attachmentDetails, scroll);
            Assert.True(attachmentDetails.Focus());
            Assert.Contains(Descendants<ScrollViewer>(attachmentDetails), viewer => viewer.ScrollableHeight > 0);
            Capture(window, "Editor-attachment-selected-error");
            var copiedFile = localFile with { CopyStatus = "Скопировано", CopyName = "Пример (2).pdf", CopyError = null };
            editor.ApplyCopyStatus(new DocumentDetail { Id = document.Id, Version = document.Version, SharedCopy = copied, Attachments = [copiedFile] });
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Same(copiedFile, editor.SelectedAttachment);
            Assert.Contains(copiedFile.CopyName, attachmentDetails.Text);
            Assert.DoesNotContain("Ошибка копирования", attachmentDetails.Text);
            editor.SelectedAttachment = null;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(attachmentDetails.IsVisible);

            void CheckDisclosure(bool expanded, Action change)
            {
                change();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(expanded, details.IsExpanded);
                Assert.Equal(expanded, status.IsVisible);
                if (expanded) Assert.True(status.ActualHeight > 0);
            }

            void AssertLocalStatus(string expected)
            {
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(expected, local.Text);
                Assert.Equal(expected, UIElementAutomationPeer.CreatePeerForElement(local)!.GetName());
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(local));
            }
        }
        finally { window.Close(); }
    }

    private static void VerifyPdfSelection(LocalJournal api, Window owner)
    {
        PdfTextLine[] lines = [new("Первая строка", .1, .1, .03, Width: .45), new("Вторая строка", .1, .15, .03, Width: .4),
            .. PdfImportTests.FourLineSubject(), new("Соседний адресат", .65, .30, .025, Width: .25),
            new(new string('Ж', 501), .1, .7, .03, Width: .7), new("11.11.2026 № 04-04/151", .1, .5, .03, Width: .5),
            new("12.11.2026 № 111; 13.11.2026 № 222", .1, .58, .03, Width: .7), new("ИСХ-12/3", .1, .64, .025, Width: .25)];
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 600, 800));
            foreach (var line in lines.Where(l => l.Text.Length < 100))
                drawing.DrawText(new FormattedText(line.Text, System.Globalization.CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight,
                    new Typeface("Arial"), 16, Brushes.Black, 1), new Point(line.Left * 600, line.Top * 800));
        }
        var image = new RenderTargetBitmap(600, 800, 96, 96, PixelFormats.Pbgra32); image.Render(visual); image.Freeze();
        var result = new PdfImportResult("Синтетический текст", "Только синтетический PDF", new("Автоподсказка отправителя", "Автоподсказка темы"), "Проверьте текст.")
            { PageImage = image, Lines = lines, CanSelectText = true };
        var empty = new PdfSuggestionsWindow(result, new DocumentEditorViewModel(api, null, []));
        Assert.Null(empty.Selection);
        Assert.Contains("добавится во вложения", ((TextBlock)empty.FindName("ApplyNotice")).Text);
        empty.Dispatcher.InvokeAsync(() => ((Button)empty.FindName("ApplySelection")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Assert.True(empty.ShowDialog());
        Assert.Equal(new PdfSuggestions("Автоподсказка отправителя", "Автоподсказка темы"), empty.Selection);
        var editor = new DocumentEditorViewModel(api, null, []) { Sender = "Ручной отправитель карточки", Title = "Ручная тема карточки", Content = "Содержание карточки" };
        var preview = new PdfSuggestionsWindow(result, editor) { Owner = owner };
        var sender = (TextBox)preview.FindName("SenderValue"); var title = (TextBox)preview.FindName("TitleValue");
        var selectSender = (Button)preview.FindName("SelectSender"); var selectTitle = (Button)preview.FindName("SelectTitle");
        var status = (TextBlock)preview.FindName("SelectionStatus");
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var operation = preview.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                Assert.All(new[] { selectSender, selectTitle }, button =>
                {
                    Assert.True(button.IsEnabled); Assert.True(button.Focusable);
                    Assert.NotEmpty(AutomationProperties.GetName(button));
                    Assert.NotNull(new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke));
                });
                preview.SelectRegion(new(0, 0, 1, 1));
                Assert.Equal("Автоподсказка отправителя", sender.Text);
                 Click(selectSender);
                 Assert.NotEmpty(AutomationProperties.GetItemStatus(selectSender));
                 Assert.Contains("«Отправитель»", status.Text);
                 Click(selectTitle);
                 Assert.Empty(AutomationProperties.GetItemStatus(selectSender));
                 Assert.NotEmpty(AutomationProperties.GetItemStatus(selectTitle));
                 var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(preview), 0, Key.Escape)
                     { RoutedEvent = Keyboard.KeyDownEvent };
                 selectTitle.RaiseEvent(escape);
                 Assert.True(escape.Handled);
                 Assert.Empty(AutomationProperties.GetItemStatus(selectTitle));
                 preview.SelectRegion(new(.08, .28, .64, .21));
                 Assert.Equal("Автоподсказка темы", title.Text);
                 Click(selectSender); preview.SelectRegion(new(.08, .08, .5, .13));
                 Assert.Equal("Первая строка Вторая строка", sender.Text);
                 Assert.Empty(AutomationProperties.GetItemStatus(selectSender));
                Assert.Equal("Автоподсказка темы", title.Text);
                Click(selectTitle); preview.SelectRegion(new(.08, .28, .64, .21));
                Assert.Equal(PdfImportTests.FourLineSubjectText, title.Text);
                title.Text = "Прежняя ручная тема";
                Click(selectTitle); preview.SelectRegion(new(.08, .28, .85, .21));
                Assert.Equal("Прежняя ручная тема", title.Text); Assert.Contains("Прежний текст сохранён", status.Text);
                Click(selectTitle); preview.SelectRegion(new(.08, .33, .5, .16));
                Assert.Equal(PdfImportTests.FourLineSubjectText, title.Text);
                sender.Text = "Исправленный отправитель";
                Click(selectSender); preview.SelectRegion(new(.8, .8, .1, .1));
                Assert.Equal("Исправленный отправитель", sender.Text);
                Assert.Contains("нет целых", status.Text);
                Click(selectSender); preview.SelectRegion(new(1.1, .1, .2, .1));
                Assert.Equal("Исправленный отправитель", sender.Text);
                Click(selectTitle); preview.SelectRegion(new(.08, .68, .75, .08));
                Assert.Equal(PdfImportTests.FourLineSubjectText, title.Text); Assert.Contains("500", status.Text);
                var date = (TextBox)preview.FindName("DateValue"); var number = (TextBox)preview.FindName("NumberValue");
                date.Text = "12112026"; Assert.Equal("12.11.2026", date.Text);
                Click((Button)preview.FindName("SelectDate")); preview.SelectRegion(new(.08, .48, .6, .08));
                Assert.Equal("11.11.2026", date.Text);
                Click((Button)preview.FindName("SelectNumber")); preview.SelectRegion(new(.08, .48, .6, .08));
                Assert.Equal("04-04/151", number.Text);
                Click((Button)preview.FindName("SelectDate")); preview.SelectRegion(new(.08, .56, .75, .06));
                Assert.Equal("11.11.2026", date.Text); Assert.Contains("Прежний текст сохранён", status.Text);
                Click((Button)preview.FindName("SelectNumber")); preview.SelectRegion(new(.08, .56, .75, .06));
                Assert.Equal("04-04/151", number.Text); Assert.Contains("Прежний текст сохранён", status.Text);
                Click((Button)preview.FindName("SelectNumber")); preview.SelectRegion(new(.08, .63, .3, .04));
                Assert.Equal("ИСХ-12/3", number.Text);
                date.Clear(); number.Clear();

                var layer = (Canvas)preview.FindName("SelectionLayer"); var page = (Image)preview.FindName("PageImage");
                var scroll = (ScrollViewer)preview.FindName("PreviewScroll"); var zoom = (Slider)preview.FindName("Zoom");
                var body = (ScrollViewer)preview.FindName("PdfScroll");
                var root = (FrameworkElement)preview.Content;
                var apply = (Button)preview.FindName("ApplySelection");
                preview.MinWidth = 640;
                foreach (var width in new[] { 1200d, 760d, 640d })
                {
                    preview.Width = width;
                    preview.Height = width <= 760 ? preview.MinHeight : 820;
                    foreach (var scale in new[] { 1d, 3d })
                    {
                        zoom.Value = scale;
                        preview.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        scroll.ScrollToHorizontalOffset(60); scroll.ScrollToVerticalOffset(150);
                        preview.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        Assert.Equal(new Rect(layer.RenderSize), page.TransformToVisual(layer).TransformBounds(new Rect(page.RenderSize)));
                        Assert.True(scroll.ViewportHeight >= 60, $"PDF {width}, {scale}×: preview viewport {scroll.ViewportHeight}");
                         var layout = (Grid)preview.FindName("PdfLayout");
                         var fields = (ScrollViewer)preview.FindName("FieldsScroll");
                         var splitter = (GridSplitter)preview.FindName("PdfSplitter");
                         Assert.True(splitter.Focusable);
                         Assert.Equal(width == 640 ? GridResizeDirection.Rows : GridResizeDirection.Columns, splitter.ResizeDirection);
                          Assert.InRange(width == 640 ? splitter.ActualHeight : splitter.ActualWidth, 13, 15);
                        Assert.Equal(width == 640 ? 2 : 0, Grid.GetRow(fields));
                        Assert.True(fields.ViewportHeight >= 100);
                        Assert.True(layout.ActualWidth > 0);
                        body.ScrollToBottom();
                        preview.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        AssertInViewport(status, root);
                        AssertInViewport(apply, root);
                        var first = layer.TranslatePoint(new(layer.ActualWidth * .1, layer.ActualHeight * .1), scroll);
                        var last = layer.TranslatePoint(new(layer.ActualWidth * .6, layer.ActualHeight * .2), scroll);
                        var area = PdfTextSelection.Normalize(scroll.TranslatePoint(last, layer), scroll.TranslatePoint(first, layer), layer.RenderSize);
                        Assert.Equal(.1, area.Left, 8); Assert.Equal(.1, area.Top, 8);
                        Assert.Equal(.5, area.Width, 8); Assert.Equal(.1, area.Height, 8);
                        first = layer.TranslatePoint(new(layer.ActualWidth * .08, layer.ActualHeight * .33), scroll);
                        last = layer.TranslatePoint(new(layer.ActualWidth * .58, layer.ActualHeight * .49), scroll);
                        Click(selectTitle); preview.SelectRegion(PdfTextSelection.Normalize(scroll.TranslatePoint(last, layer), scroll.TranslatePoint(first, layer), layer.RenderSize));
                        Assert.Equal(PdfImportTests.FourLineSubjectText, title.Text);
                        Assert.True(PdfTextSelection.Normalize(new(-30, 20), new(-1, 80), layer.RenderSize).IsEmpty);
                        if (scale > 1) { Assert.True(scroll.HorizontalOffset > 0); Assert.True(scroll.VerticalOffset > 0); }
                    }
                }
                title.BringIntoView();
                preview.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(title.Focus()); Assert.False(title.IsReadOnly); Assert.Equal(500, title.MaxLength);
                var fieldsScroll = (ScrollViewer)preview.FindName("FieldsScroll");
                AssertInViewport(title, fieldsScroll);
                 AssertInViewport(apply, root);
                Capture(preview, "PDF-stacked-compact");
                title.SelectAll(); title.SelectedText = "Ручная правка темы";
                Assert.Null(preview.Selection);
                Click((Button)preview.FindName("ApplySelection"));
            }
            finally { if (preview.IsVisible) preview.Close(); }
        });
        var applied = preview.ShowDialog();
        operation.Task.GetAwaiter().GetResult();
        Assert.True(applied);
        Assert.Equal(new PdfSuggestions("Исправленный отправитель", "Ручная правка темы"), preview.Selection);
        Assert.Equal("Ручной отправитель карточки", editor.Sender); Assert.Equal("Ручная тема карточки", editor.Title);
        editor.ApplyPdfSuggestions(preview.Selection!);
        Assert.Equal("Ручной отправитель карточки", editor.Sender); Assert.Equal("Ручная тема карточки", editor.Title);
        Assert.Equal("Содержание карточки", editor.Content); Assert.Empty(editor.Attachments);
    }

    [Fact]
    public async Task Main_filter_badges_track_applied_conditions_without_applying_drafts_on_refresh()
    {
        using var data = new ClientDatabase();
        await data.Journal.SaveEmployee(null, new("Синтетический сотрудник", true));
        var vm = new MainViewModel(data.Journal);
        await vm.Initialize();
        Assert.Equal("В текущих документах пока нет записей.", vm.EmptySearchMessage);
        await data.Journal.Save(null, new());
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Empty(vm.EmptySearchMessage);
        var original = vm.AppliedFilter;
        Assert.False(vm.HasPendingFilters); Assert.Equal("Фильтры", vm.FilterButtonText); Assert.Empty(vm.AppliedSearchSummary);
        var notifications = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.HasPendingFilters)) notifications++; };
        vm.Text = "Поиск"; vm.Year = "2026"; vm.Number = "1";
        vm.DateFrom = new(2026, 1, 1); vm.DateTo = new(2026, 12, 31);
        vm.IncomingFrom = new(2026, 2, 1); vm.IncomingTo = new(2026, 2, 28);
        vm.IncomingNumber = "ИСХ-1"; vm.Sender = "Отправитель"; vm.Title = "Тема"; vm.Content = "Содержание";
        vm.Employee = vm.EmployeeOptions.Single(e => e.Id != Guid.Empty);
        vm.TransferFrom = new(2026, 3, 1); vm.TransferTo = new(2026, 3, 31);
        vm.Archive = "all"; vm.SharedCopy = "unconfirmed"; vm.Sort = "title"; vm.Descending = false; vm.PageSize = 25;
        Assert.Equal(19, notifications); Assert.True(vm.HasPendingFilters);
        Assert.Same(original, vm.AppliedFilter); Assert.Equal("Фильтры", vm.FilterButtonText);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.HasPendingFilters); Assert.Single(vm.Documents); Assert.Same(original, vm.AppliedFilter);
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.False(vm.HasPendingFilters); Assert.Equal("Фильтры · 13", vm.FilterButtonText);
        Assert.Equal("По этим условиям ничего не найдено.", vm.EmptySearchMessage);
        Assert.Equal("title", vm.AppliedFilter!.Sort); Assert.Equal(25, vm.AppliedFilter.PageSize);
        foreach (var text in new[] { "Поиск: Поиск", "Год: 2026", "№ регистрации: 1", "01.01.2026", "28.02.2026", "31.03.2026",
            "ИСХ-1", "Отправитель", "Тема", "Содержание", "Синтетический сотрудник", "Состояние: Все", "Общая копия: Не подтверждена", "↑", "25 строк" })
            Assert.Contains(text, vm.AppliedFilterSummary);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.False(vm.HasPendingFilters); Assert.Equal("Фильтры", vm.FilterButtonText); Assert.Single(vm.Documents);
        Assert.Empty(vm.EmptySearchMessage);
        Assert.All(new[] { vm.Text, vm.Year, vm.Number, vm.IncomingNumber, vm.Sender, vm.Title, vm.Content }, Assert.Empty);
        Assert.All(new[] { vm.DateFrom, vm.DateTo, vm.IncomingFrom, vm.IncomingTo, vm.TransferFrom, vm.TransferTo }, date => Assert.Null(date));
        Assert.Equal(Guid.Empty, vm.Employee!.Id); Assert.Equal("active", vm.Archive);
        Assert.Equal("all", vm.SharedCopy); Assert.Equal("all", vm.AppliedFilter.SharedCopy);
        Assert.Equal("number", vm.Sort); Assert.True(vm.Descending); Assert.Equal(50, vm.PageSize);
    }

    [Fact]
    public async Task Attachment_actions_distinguish_pending_saved_dirty_busy_and_archived_files()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        Assert.Equal("Карточка не сохранена", editor.State);
        var path = Path.Combine(Path.GetDirectoryName(data.Configuration["Storage:Root"])!, "synthetic-attachment.txt");
        File.WriteAllText(path, "Синтетическое вложение");
        editor.StageFile(path); editor.SelectedAttachment = Assert.Single(editor.Attachments);
        Assert.True(editor.CanDeleteAttachment); Assert.False(editor.CanReadAttachment);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Сохранено локально", editor.State);
        editor.SelectedAttachment = Assert.Single(editor.Attachments);
        Assert.True(editor.CanReadAttachment); Assert.True(editor.CanDeleteAttachment);
        editor.IsDirty = true;
        Assert.Equal("Есть несохранённые изменения", editor.State);
        Assert.True(editor.CanReadAttachment); Assert.False(editor.CanDeleteAttachment); Assert.False(editor.CanAddFiles);
        editor.IsBusy = true;
        Assert.False(editor.CanReadAttachment); Assert.False(editor.CanDeleteAttachment);
        editor.IsBusy = editor.IsDirty = false;
        var archived = await data.Journal.GetDocument(editor.Current!.Id);
        archived.IsArchived = true;
        var archiveEditor = new DocumentEditorViewModel(data.Journal, archived, []) { SelectedAttachment = archived.Attachments[0] };
        Assert.True(archiveEditor.CanReadAttachment); Assert.False(archiveEditor.CanDeleteAttachment); Assert.False(archiveEditor.CanAddFiles);
        editor.SelectedAttachment = null;
        Assert.False(editor.CanReadAttachment); Assert.False(editor.CanDeleteAttachment);
        Assert.Equal("Синтетическое вложение", File.ReadAllText(path));
    }

    [Theory][InlineData("")][InlineData("Несохранённые правки")]
    public async Task Editor_blocks_editing_until_the_pending_save_has_finished(string title)
    {
        using var data = new ClientDatabase();
        var api = data.Journal;
        await using var db = data.Source.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new DocumentEditorViewModel(api, null, []) { Title = title };
        var notifications = new List<string?>();
        editor.PropertyChanged += (_, e) =>
        {
            notifications.Add(e.PropertyName);
            if (e.PropertyName == nameof(editor.CanManageFiles) && editor.IsBusy) busy.TrySetResult();
        };
        var pending = Task.Run(() => editor.SaveCommand.ExecuteAsync(null));
        try
        {
            await busy.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(editor.IsBusy); Assert.False(editor.CanEdit); Assert.True(editor.IsReadOnly);
            Assert.False(editor.CanSave); Assert.False(editor.CanManageFiles);
            Assert.Contains(nameof(editor.CanEdit), notifications); Assert.Contains(nameof(editor.IsReadOnly), notifications);
        }
        finally
        {
            await transaction.RollbackAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.False(editor.IsBusy); Assert.True(editor.CanEdit); Assert.False(editor.IsReadOnly);
        Assert.False(editor.CanSave); Assert.False(editor.IsDirty);
        Assert.Equal(editor.Title, editor.Current!.Title);
        Assert.Equal(title, editor.Current.Title);
        Assert.Empty(editor.Current.Sender); Assert.Empty(editor.Current.IncomingNumber); Assert.Empty(editor.Current.Content);
        Assert.Null(editor.Current.IncomingDate); Assert.Empty(editor.Current.Employees);
    }

    [Fact] public async Task Editor_separates_registration_correction_from_normal_editing_and_applies_the_new_date_and_version()
    {
        using var data = new ClientDatabase(); var journal = data.Journal;
        var original = await journal.Save(null, new() { RegistrationDate = new(2466, 1, 1), Title = "Не менять" });
        var editor = new DocumentEditorViewModel(journal, original, []);
        Assert.False(editor.CanEditRegistrationDate); Assert.True(editor.CanCorrectRegistration);
        editor.IsDirty = true; Assert.False(editor.CanCorrectRegistration); editor.IsDirty = false;
        editor.IsBusy = true; Assert.False(editor.CanCorrectRegistration); editor.IsBusy = false;
        var result = await journal.CorrectRegistration(original.Id, new(new(2467, 2, 3), 2467, 20, "Исправление", original.Version));
        editor.Apply(result);
        Assert.Equal(new DateTime(2467, 2, 3), editor.RegistrationDate); Assert.Equal(20, editor.Current!.Number);
        Assert.Equal(original.Version + 1, editor.Current.Version); Assert.False(editor.IsDirty); Assert.False(editor.CanSave);
        Assert.Equal("Не менять", editor.Title); Assert.False(editor.CanEditRegistrationDate);
        editor.ApplyCopyStatus(new DocumentDetail { Id = result.Id, Version = result.Version,
            SharedCopy = new SharedCopyInfo(@"D:\Previous\2466\1", true, 1, 1, null, null) { RegistrationMismatch = true } });
        Assert.False(editor.CanCopy); Assert.Contains("папка осталась прежней", editor.CopySummary); Assert.Contains("остановлено", editor.CopySummary);
    }

    [Fact] public async Task Editor_exposes_a_separate_confirmed_move_with_both_paths_and_pending_retry_without_losing_attachments()
    {
        using var data = new ClientDatabase(); var journal = data.Journal;
        var d = await journal.Save(null, new());
        var attachment = new AttachmentInfo(Guid.NewGuid(), "pending.bin", 2, DateTimeOffset.UtcNow);
        var copy = new SharedCopyInfo(@"D:\Test\2025\1", true, 0, 1, null, null)
        { RegistrationMismatch = true, MoveTargetFolder = @"D:\Test\2026\25" };
        d.SharedCopy = copy; d.Attachments = [attachment];
        var editor = new DocumentEditorViewModel(journal, d, []);
        Assert.True(editor.CanMoveFolder); Assert.False(editor.CanCopy); Assert.Contains("Перенести", editor.MoveAction);
        var confirmation = DocumentEditorWindow.MoveConfirmation(d);
        Assert.Contains(copy.Folder, confirmation); Assert.Contains(copy.MoveTargetFolder, confirmation); Assert.Contains("не объединяются", confirmation); Assert.Contains("отдельное действие", confirmation);
        Assert.Contains("создание новой папки не поддерживается", confirmation); Assert.Contains("не заменяется пустой", confirmation);
        Assert.DoesNotContain("будет создана", confirmation);
        editor.IsDirty = true; Assert.False(editor.CanMoveFolder); editor.IsDirty = false;
        editor.IsBusy = true; Assert.False(editor.CanMoveFolder); editor.IsBusy = false;
        editor.ApplyCopyStatus(new DocumentDetail { Id = d.Id, Version = d.Version, Attachments = [attachment],
            SharedCopy = copy with { MovePending = true, MoveError = "Нет диска", MoveAttemptAt = DateTimeOffset.UtcNow } });
        Assert.True(editor.CanMoveFolder); Assert.False(editor.CanCorrectRegistration); Assert.False(editor.CanCopy);
        Assert.Contains("Повторить перенос", editor.MoveAction); Assert.Contains("Нет диска", editor.CopySummary); Assert.Contains("может уже быть", editor.CopySummary);
        Assert.Equal(attachment, Assert.Single(editor.Attachments)); Assert.False(editor.IsDirty);
        editor.ApplyCopyStatus(new DocumentDetail { Id = d.Id, Version = d.Version, Attachments = [attachment], SharedCopy = copy with
            { Folder = copy.MoveTargetFolder!, RegistrationMismatch = false, MovePending = false } });
        Assert.False(editor.CanMoveFolder); Assert.True(editor.CanCopy); Assert.True(editor.CanCorrectRegistration); Assert.Equal(attachment, Assert.Single(editor.Attachments));
    }

    private static void ChangeExpansionAndWait(Expander expander, bool expanded, Action? change = null)
    {
        expander.ApplyTemplate();
        var frame = new DispatcherFrame();
        bool HasSettled()
        {
            if (expander.IsExpanded != expanded || expander.Template.FindName("PART_Content", expander) is not FrameworkElement content) return false;
            return expanded ? content.IsVisible && content.ActualHeight > 0 &&
                expander.Template.FindName("ContentPanel", expander) is UIElement { Opacity: 1 }
                : content.Visibility == Visibility.Collapsed;
        }
        var deadline = DateTime.UtcNow.AddSeconds(2);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (HasSettled() || DateTime.UtcNow >= deadline) frame.Continue = false; };
        try
        {
            if (change is not null) change();
            else
            {
                var provider = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IExpandCollapseProvider>(new ExpanderAutomationPeer(expander).GetPattern(PatternInterface.ExpandCollapse));
                if (expanded) provider.Expand(); else provider.Collapse();
            }
            // MaterialDesign changes content visibility on an animation tick, not when the dispatcher first becomes idle.
            if (!HasSettled()) { timer.Start(); Dispatcher.PushFrame(frame); }
            Assert.True(HasSettled(), $"{expander.Name}: transition to {(expanded ? "Expanded" : "Collapsed")} did not complete; IsExpanded={expander.IsExpanded}, visible={expander.IsVisible}.");
            Assert.Equal(expanded, expander.IsExpanded);
            expander.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        finally { timer.Stop(); }
    }

    private static void WaitUntilIdle(MainViewModel vm) => WaitFor(() => !vm.IsBusy);

    private static void WaitFor(Func<bool> ready)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        var deadline = DateTime.UtcNow.AddSeconds(10);
        timer.Tick += (_, _) =>
        {
            if (ready() || DateTime.UtcNow > deadline) frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(ready(), "The UI did not finish the operation.");
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("JOURNAL_UI_CAPTURE_DIR") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        var view = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, view.ActualWidth, view.ActualHeight);
            drawing.DrawRectangle(window.Background, null, bounds);
            drawing.DrawRectangle(new VisualBrush(view), null, bounds);
        }
        image.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(directory, name + ".png")); encoder.Save(file);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void VerifyWordSelection(Window owner)
    {
        const string sample = "Испытательная организация\r\nО согласовании\r\nпроекта";
        var dialog = new WordSuggestionsWindow(new string('Я', 120) + ".docx", sample, canAttach: true) { Owner = owner, Width = 460, Height = 480 };
        Exception? failure = null;
        dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            try
            {
                var source = (TextBox)dialog.FindName("WordText");
                var selectSender = (Button)dialog.FindName("SelectSender");
                var selectTitle = (Button)dialog.FindName("SelectTitle");
                var apply = (Button)dialog.FindName("ApplyAction");
                var attach = (CheckBox)dialog.FindName("AttachSource");
                Assert.True(source.IsReadOnly);
                Assert.False(selectSender.IsEnabled);
                Assert.False(apply.IsEnabled);
                Assert.False(dialog.AttachFile);
                Assert.True(attach.IsVisible);
                attach.IsChecked = true;
                Assert.True(dialog.AttachFile);
                Assert.True(apply.IsEnabled);
                attach.IsChecked = false;
                Assert.False(apply.IsEnabled);
                Capture(dialog, "Word-compact");
                Assert.True(source.Focus());
                source.Select(0, "Испытательная организация".Length);
                Assert.True(selectSender.IsEnabled);
                Assert.True(selectSender.Focus());
                selectSender.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var start = source.Text.IndexOf("О согласовании", StringComparison.Ordinal);
                Assert.True(source.Focus());
                source.Select(start, source.Text.Length - start);
                Assert.True(selectTitle.IsEnabled);
                Assert.True(selectTitle.Focus());
                selectTitle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(apply.IsEnabled);
                attach.IsChecked = true;
                dialog.UpdateLayout();
                AssertInViewport(apply, (FrameworkElement)dialog.Content);
                AssertInViewport(source, (FrameworkElement)dialog.Content);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception ex) { failure = ex; dialog.Close(); }
        });
        var applied = dialog.ShowDialog();
        Assert.Null(failure);
        Assert.True(applied);
        Assert.True(dialog.AttachFile);
        Assert.Equal(("Испытательная организация", "О согласовании проекта"), dialog.Selection);
    }

    private void VerifyDeletionChoices(Window owner)
    {
        foreach (var (choice, expected) in new (string?, bool?)[] { (null, null), ("Cancel", null), ("LocalOnly", false), ("WithCopies", true) })
        {
            Exception? failure = null;
            owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var dialog = Application.Current.Windows.OfType<DeletionWindow>().Single();
                try
                {
                    Assert.Same(owner, dialog.Owner);
                    var cancel = (Button)dialog.FindName("Cancel");
                    Assert.True(cancel.IsDefault && cancel.IsCancel);
                    Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
                    if (choice is not null)
                    {
                        var button = (Button)dialog.FindName(choice);
                        var peer = new ButtonAutomationPeer(button);
                        var invoke = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
                        invoke.Invoke();
                        return;
                    }
                }
                catch (Exception ex) { failure = ex; }
                dialog.Close();
            });
            var actual = Ui.ConfirmDeletion(owner, "Удалить тестовое вложение?");
            Assert.Null(failure);
            Assert.Equal(expected, actual);
        }
        output.WriteLine("Deletion dialog: default cancel, dismissal and both explicit choices verified.");
    }

    private static void AssertInViewport(FrameworkElement element, ScrollViewer scroll)
    {
        var presenter = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
        AssertInViewport(element, presenter);
    }

    private static void AssertInViewport(FrameworkElement element, FrameworkElement container)
    {
        var bounds = element.TransformToAncestor(container).TransformBounds(new Rect(element.RenderSize));
        var viewport = new Rect(container.RenderSize); viewport.Inflate(1, 1);
        Assert.True(viewport.Contains(bounds), $"{element.Name} bounds {bounds} outside {container.Name} viewport {viewport}");
    }

}
