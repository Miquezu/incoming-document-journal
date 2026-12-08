using System.Windows;

namespace Journal.Client;

internal partial class DeletionWindow : Window
{
    internal bool DeleteNetworkCopies { get; private set; }

    internal DeletionWindow(string message)
    {
        InitializeComponent();
        Question.Text = message;
        Loaded += (_, _) => Cancel.Focus();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        DeleteNetworkCopies = ReferenceEquals(sender, WithCopies);
        DialogResult = true;
    }
}
