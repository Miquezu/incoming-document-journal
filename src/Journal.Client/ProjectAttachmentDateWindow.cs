using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Journal.Contracts;

namespace Journal.Client;

internal sealed class ProjectAttachmentDateWindow : Window
{
    public DateOnly? FileDate => calendar.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null;
    private readonly Calendar calendar = new() { HorizontalAlignment = HorizontalAlignment.Center };

    public ProjectAttachmentDateWindow(CustomerOrderAttachmentInfo file)
    {
        Title = "Дата файла";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "AppWindow");
        ResizeMode = ResizeMode.NoResize;
        AutomationProperties.SetName(calendar, "Дата файла проекта");
        if (file.FileDate is { } date)
        {
            calendar.DisplayDate = date.ToDateTime(TimeOnly.MinValue);
            calendar.SelectedDate = calendar.DisplayDate;
        }

        var clear = new Button { Content = "Очистить", Tag = "Close" };
        clear.Click += (_, _) => calendar.SelectedDate = null;
        var save = new Button { Content = "Сохранить", Tag = "ContentSaveOutline" };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) => DialogResult = true;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(clear);
        actions.Children.Add(new Button { Content = "Отмена", Tag = "Close", IsCancel = true });
        actions.Children.Add(save);
        var footer = new Border { Child = actions };
        footer.SetResourceReference(StyleProperty, "FooterBar");
        var heading = new TextBlock { Text = file.FileName, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = file.FileName, Margin = new Thickness(4, 4, 4, 8) };
        heading.SetResourceReference(StyleProperty, "SectionTitle");
        heading.TextWrapping = TextWrapping.NoWrap;
        Content = new StackPanel { Margin = new Thickness(12), Children =
        {
            heading,
            calendar,
            footer
        } };
    }
}
