using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using TeleDisco.App.ViewModels;

namespace TeleDisco.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.Login.TwoFactorPasswordCleared += () =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                TwoFactorPasswordBox.Clear();
                QrTwoFactorPasswordBox.Clear();
            });
        };

        _viewModel.LogLines.CollectionChanged += OnLogLinesChanged;
    }

    private void OnLogLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && LogListBox.Items.Count > 0)
        {
            Dispatcher.InvokeAsync(() =>
            {
                var last = LogListBox.Items[^1];
                LogListBox.ScrollIntoView(last);
            });
        }
    }

    private void TwoFactorPasswordBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox pb)
        {
            _viewModel.Login.TwoFactorPassword = pb.Password;
        }
    }
}
