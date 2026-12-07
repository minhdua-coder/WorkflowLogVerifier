using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using WorkflowLogVerifier.Core;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.App;

/// <summary>Xem một event: thông tin chung + payload JSON được tô màu, kèm nút sao chép.</summary>
public partial class JsonViewer : UserControl
{
    public static readonly DependencyProperty EventProperty = DependencyProperty.Register(
        nameof(Event), typeof(LogEvent), typeof(JsonViewer),
        new PropertyMetadata(null, (d, _) => ((JsonViewer)d).Render()));

    public LogEvent? Event
    {
        get => (LogEvent?)GetValue(EventProperty);
        set => SetValue(EventProperty, value);
    }

    string _payload = "";
    string _header = "";
    readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public JsonViewer()
    {
        InitializeComponent();
        _statusTimer.Tick += (_, _) => { Status.Text = ""; _statusTimer.Stop(); };
        Render();
    }

    static readonly Brush Muted = Frozen("#6B7280");
    static readonly Brush Dark = Frozen("#1F2937");

    static Brush Frozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    void Render()
    {
        var e = Event;
        CopyPayloadBtn.IsEnabled = CopyAllBtn.IsEnabled = CopyRawBtn.IsEnabled = e != null;
        var doc = new FlowDocument { PagePadding = new Thickness(8), FontFamily = Rtb.FontFamily, FontSize = Rtb.FontSize };
        var p = new Paragraph { Margin = new Thickness(0), LineHeight = double.NaN };
        doc.Blocks.Add(p);

        if (e == null)
        {
            _payload = _header = "";
            p.Inlines.Add(new Run("Chọn một dòng log để xem payload đầy đủ.") { Foreground = Muted });
            Rtb.Document = doc;
            return;
        }

        _payload = JsonUtil.PrettyJson(e.PayloadJson);
        void Line(string label, string value)
        {
            p.Inlines.Add(new Run(label + ": ") { Foreground = Muted });
            p.Inlines.Add(new Run(value) { Foreground = Dark, FontWeight = FontWeights.SemiBold });
            p.Inlines.Add(new LineBreak());
        }
        Line("id", e.Id);
        Line("workflow_run_id", e.WorkflowRunId);
        Line("node_key", e.NodeKey);
        Line("event_type", e.EventType);
        Line("create_at", e.CreatedAtRaw + $"   (dòng CSV {e.RowNumber})");
        p.Inlines.Add(new LineBreak());

        _header = $"id: {e.Id}\nworkflow_run_id: {e.WorkflowRunId}\nnode_key: {e.NodeKey}\nevent_type: {e.EventType}\ncreate_at: {e.CreatedAtRaw}\n(dòng CSV {e.RowNumber})";

        JsonHighlighter.Append(p, _payload);
        if (_payload.Length > JsonHighlighter.MaxColorizeChars)
        {
            p.Inlines.Add(new LineBreak());
            p.Inlines.Add(new Run($"(payload dài {_payload.Length:N0} ký tự nên không tô màu; vẫn sao chép được đầy đủ)") { Foreground = Muted, FontStyle = FontStyles.Italic });
        }
        Rtb.Document = doc;
        Rtb.ScrollToHome();
    }

    void CopyPayload_Click(object sender, RoutedEventArgs e) => Copy(_payload, "Đã sao chép payload ✔");
    void CopyAll_Click(object sender, RoutedEventArgs e) => Copy(_header + "\n\n" + _payload, "Đã sao chép cả event ✔");
    void CopyRaw_Click(object sender, RoutedEventArgs e) => Copy(Event?.PayloadJson ?? "", "Đã sao chép nguyên văn ✔");

    void Copy(string text, string okMessage)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                ShowStatus(okMessage);
                return;
            }
            catch (COMException) { System.Threading.Thread.Sleep(60); } // clipboard đang bị app khác giữ
        }
        ShowStatus("Không ghi được vào clipboard, thử lại");
    }

    void ShowStatus(string msg)
    {
        Status.Text = msg;
        _statusTimer.Stop();
        _statusTimer.Start();
    }
}
