using System.IO;
using System.Windows;

namespace Journal.Client;

internal partial class WordSuggestionsWindow : Window
{
    internal WordSuggestionsWindow(string fileName, string text, bool canAttach = false)
    {
        InitializeComponent();
        SourceName.Text = fileName;
        SourceName.ToolTip = fileName;
        if (Path.GetExtension(fileName).Equals(".doc", StringComparison.OrdinalIgnoreCase))
            PreviewHelp.Text += " В DOC могут быть видны строки, которые скрыты в Word. Сверьте выбранное с оригиналом.";
        WordText.Text = text;
        AttachSource.Visibility = canAttach ? Visibility.Visible : Visibility.Collapsed;
        AttachSource.Checked += (_, _) => UpdateApply();
        AttachSource.Unchecked += (_, _) => UpdateApply();
        WordText.SelectionChanged += (_, _) => UpdateSelection();
        SenderValue.TextChanged += (_, _) => UpdateApply();
        TitleValue.TextChanged += (_, _) => UpdateApply();
    }

    internal (string Sender, string Title) Selection => (SenderValue.Text.Trim(), TitleValue.Text.Trim());
    internal bool AttachFile => AttachSource.Visibility == Visibility.Visible && AttachSource.IsChecked == true;

    private string SelectedValue() => string.Join(" ", WordText.SelectedText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private void UpdateSelection()
    {
        var length = SelectedValue().Length;
        SelectSender.IsEnabled = SelectTitle.IsEnabled = length is > 0 and <= 500;
        const string tooLong = "Выделите не более 500 символов.";
        if (length > 500 && SelectionHelp.Visibility != Visibility.Visible)
        {
            SelectionHelp.Text = tooLong;
            SelectionHelp.Visibility = Visibility.Visible;
            Ui.Announce(SelectionHelp);
        }
        else if (length <= 500) SelectionHelp.Visibility = Visibility.Collapsed;
    }

    private void OnAssign(object sender, RoutedEventArgs e)
    {
        var value = SelectedValue();
        if (value.Length is > 0 and <= 500)
            (sender == SelectSender ? SenderValue : TitleValue).Text = value;
    }

    private void UpdateApply() => ApplyAction.IsEnabled =
        AttachFile || !string.IsNullOrWhiteSpace(SenderValue.Text) || !string.IsNullOrWhiteSpace(TitleValue.Text);

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (ApplyAction.IsEnabled) DialogResult = true;
    }
}
