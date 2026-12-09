using System.Windows.Controls;

namespace CallRecording.Views;

/// <summary>
/// 系统配置页。只承载 XAML 页面结构与控件字段；事件处理仍由 MainWindow 统一订阅，
/// 这样本轮页面拆分不会把拖拽捕获/设备枚举等行为代码一起搬家引入回归。
/// </summary>
public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }
}
