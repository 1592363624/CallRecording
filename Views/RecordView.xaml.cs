using System.Windows.Controls;

namespace CallRecording.Views;

/// <summary>
/// 录制中心页。只承载 XAML 与控件字段；ListBox 的复制/双击事件由 MainWindow 统一订阅。
/// </summary>
public partial class RecordView : UserControl
{
    public RecordView()
    {
        InitializeComponent();
    }
}
