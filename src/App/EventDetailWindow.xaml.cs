using System.Windows;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.App;

public partial class EventDetailWindow : Window
{
    public EventDetailWindow(LogEvent e)
    {
        InitializeComponent();
        Title = $"Event #{e.Id} — {e.NodeKey} / {e.EventType}";
        Viewer.Event = e;
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
