using System.Windows;
using System.Windows.Controls;

namespace WorkflowLogVerifier.App;

/// <summary>Ô chọn nhiều bằng checkbox; DataContext là <see cref="MultiFilter"/>.</summary>
public partial class MultiSelectBox : UserControl
{
    DateTime _closedAt = DateTime.MinValue;

    public MultiSelectBox()
    {
        InitializeComponent();
    }

    void Toggle_Click(object sender, RoutedEventArgs e)
    {
        // Popup StaysOpen=False tự đóng khi bấm ra ngoài (kể cả bấm lại nút này) → bỏ qua cú click ngay sau khi vừa đóng
        if ((DateTime.UtcNow - _closedAt).TotalMilliseconds < 250) return;
        Pop.IsOpen = true;
    }

    void Pop_Closed(object? sender, EventArgs e) => _closedAt = DateTime.UtcNow;
}
