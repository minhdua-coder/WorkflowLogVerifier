using System.Windows;
using System.Windows.Threading;

namespace WorkflowLogVerifier.App;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnUnhandled;
    }

    static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.ToString(), "Lỗi không mong đợi", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
