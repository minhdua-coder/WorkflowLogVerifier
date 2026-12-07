using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.App;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        ApiKeyBox.Password = _vm.Settings.ApiKey;
        UpdateResolvedUrl();
        _vm.Settings.PropertyChanged += (_, _) => UpdateResolvedUrl();
        _vm.ChatItems.CollectionChanged += (_, _) =>
            Dispatcher.BeginInvoke(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    void UpdateResolvedUrl()
    {
        _vm.RefreshResolvedUrl();
        ResolvedRun.Text = _vm.ResolvedUrl;
    }

    void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
        => _vm.Settings.ApiKey = ApiKeyBox.Password;

    void EvidenceGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (EvidenceGrid.SelectedItem is EvidenceItem ev) _vm.OpenEvent(ev.EventId, ev.RunId);
    }

    void TraceBox_TextChanged(object sender, TextChangedEventArgs e) => TraceBox.ScrollToEnd();

    void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            if (_vm.SendChatCommand.CanExecute(null)) _vm.SendChatCommand.Execute(null);
            e.Handled = true;
        }
    }

    void Window_Closing(object? sender, CancelEventArgs e) => _vm.Shutdown();
}
