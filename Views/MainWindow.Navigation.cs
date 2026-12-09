using System.Windows.Controls;
using CallRecording.Models;
using CallRecording.ViewModels;
using NLog;

namespace CallRecording.Views;

/// <summary>
/// 左侧导航的页面装载逻辑。单独一个 partial 文件，避免把 UI 装载代码混进
/// MainWindow.xaml.cs 里那堆窗口过程 / 更新检测 / 拖拽捕获的逻辑中。
/// </summary>
public partial class MainWindow
{
    private static readonly Logger navLogger = LogManager.GetCurrentClassLogger();

    // 录音文件页第一次打开时才建 ViewModel —— 它的构造函数会立刻扫一遍录音目录，
    // 放在 XAML 里等于每次启动都白扫一次盘。
    private bool _audioManagerLoaded;

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // XAML 解析阶段 SelectedIndex="0" 就会触发一次，那时后面的元素还没建出来
        if (AudioManagerHost is null || Nav is null) return;
        if (Nav.SelectedItem is not ListBoxItem item) return;

        // 每次进入系统配置页都重新扫描录音设备：蓝牙耳机可能在软件运行期间才连回来
        if (item.Tag as string == "Config")
        {
            RefreshPreferredMicOptions();
            return;
        }

        if (item.Tag as string != "Files") return;
        if (_audioManagerLoaded) return;

        try
        {
            // 复用主窗口那个 Logms，文件操作的记录才会出现在「录制中心」的同一份日志里。
            // 正常流程下 Loaded 已经建好 MainViewModel；兜底 new 一个只为了不让导航卡死。
            Logms? log = MainViewModel.Log;
            log ??= new Logms();
            AudioManagerHost.Content = new AudioManagerView { DataContext = new AudioManagerViewModel(log) };
            _audioManagerLoaded = true;
        }
        catch (Exception ex)
        {
            // 扫盘失败不该让整个导航卡死：记一条日志，下次再进这一页时重试
            navLogger.Warn(ex, "加载录音文件页失败");
        }
    }
}
