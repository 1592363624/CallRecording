using System.Windows.Controls;

namespace CallRecording.Views;

/// <summary>录音文件页。DataContext 由宿主（主窗口导航页或独立窗口）注入 AudioManagerViewModel。</summary>
public partial class AudioManagerView : UserControl
{
    public AudioManagerView()
    {
        InitializeComponent();
    }
}
