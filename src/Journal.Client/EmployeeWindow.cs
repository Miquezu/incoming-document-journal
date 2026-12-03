using Journal.Data;
using System.Windows;
using System.Windows.Controls;
using Journal.Contracts;
using MaterialDesignThemes.Wpf;

namespace Journal.Client;

public sealed class EmployeeWindow : Window
{
    public EmployeeWindow(LocalJournal journal, EmployeeInfo? employee)
    {
        Title = "Сотрудник"; Width = 520; Height = 340; MinWidth = 360; MinHeight = 280; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "AppWindow");
        var panel = new DockPanel { Margin = new Thickness(16) };
        var heading = new DockPanel { Margin = new Thickness(4, 0, 4, 8) };
        var icon = new PackIcon { Kind = PackIconKind.BadgeAccountHorizontalOutline, Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0) };
        icon.SetResourceReference(ForegroundProperty, "MaterialDesign.Brush.Primary");
        var title = new TextBlock { Text = "Сотрудник" };
        title.SetResourceReference(StyleProperty, "SectionTitle");
        heading.Children.Add(icon); heading.Children.Add(title); DockPanel.SetDock(heading, Dock.Top); panel.Children.Add(heading);
        var name = new TextBox { Text = employee?.FullName ?? "", MaxLength = 200 };
        HintAssist.SetHint(name, "ФИО сотрудника");
        var active = new CheckBox { Content = "Доступен для новых назначений", IsChecked = employee?.IsActive ?? true };
        var save = new Button { Content = "Сохранить", Tag = "ContentSaveOutline", IsDefault = true };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(new Button { Content = "Отмена", Tag = "Close", IsCancel = true }); actions.Children.Add(save);
        var footer = new Border { Child = actions };
        footer.SetResourceReference(StyleProperty, "FooterBar");
        DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer);
        var fields = new StackPanel(); fields.Children.Add(name); fields.Children.Add(active);
        var note = new TextBlock { Text = "Отключение не удаляет сотрудника из ранее созданных документов.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 12, 4, 4), FontSize = 12 };
        note.SetResourceReference(ForegroundProperty, "MutedBrush"); fields.Children.Add(note);
        panel.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var surface = new Border { Child = panel, Margin = new Thickness(12) };
        surface.SetResourceReference(StyleProperty, "Surface"); surface.Padding = new Thickness(0); Content = surface;
        var saving = false;
        Closing += (_, e) => { if (saving) e.Cancel = true; };
        save.Click += async (_, _) => await Ui.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("Укажите ФИО.");
            saving = true; panel.IsEnabled = false;
            try
            {
                var request = new EmployeeWrite(name.Text.Trim(), active.IsChecked == true);
                await journal.SaveEmployee(employee?.Id, request);
                saving = false; DialogResult = true;
            }
            finally { saving = false; panel.IsEnabled = true; }
        });
    }
}
