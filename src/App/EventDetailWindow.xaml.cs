using System.Windows;
using WorkflowLogVerifier.Core;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.App;

public partial class EventDetailWindow : Window
{
    readonly string _payload;

    public EventDetailWindow(LogEvent e)
    {
        InitializeComponent();
        Title = $"Event #{e.Id} — {e.NodeKey} / {e.EventType}";
        Header.Text = $"id={e.Id}   run={e.WorkflowRunId}\nnode_key={e.NodeKey}   event_type={e.EventType}\ncreate_at={e.CreatedAtRaw}   (dòng CSV {e.RowNumber})";
        _payload = JsonUtil.PrettyJson(e.PayloadJson);
        Body.Text = _payload;
    }

    void Copy_Click(object sender, RoutedEventArgs e) => Clipboard.SetText(_payload);
    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
