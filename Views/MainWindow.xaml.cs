using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Navigation;
using CallRecording.Interop;
using CallRecording.Models;
using CallRecording.Services;
using CallRecording.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Toolkit.Uwp.Notifications;
using MySharedProject;
using MySharedProject.Model;
using MySharedProject.Utiles;
using NLog;
using Application = System.Windows.Application;
using CheckBox = System.Windows.Controls.CheckBox;
using Clipboard = System.Windows.Clipboard;
using ComboBox = System.Windows.Controls.ComboBox;
using Control = System.Windows.Forms.Control;
using DataGrid = System.Windows.Controls.DataGrid;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Drawing.Point;

namespace CallRecording.Views;

public partial class MainWindow
{
    private static readonly Logger logger = LogManager.GetCurrentClassLogger();

    private bool isDragging;
    private MarkerWindow? markerWindow;

    // 页面拆分后控件位于 SettingsView 内；这里保留同名字段入口，避免把设备枚举/拖拽逻辑
    // 一次性搬进新类带来回归。事件在构造函数里统一订阅到 MainWindow 现有处理器。
    private TextBox HotkeyTextBox => SettingsPage.HotkeyTextBox;
    private TextBox EndHotkeyTextBox => SettingsPage.EndHotkeyTextBox;
    private CheckBox kjzq => SettingsPage.kjzq;
    private CheckBox ysms => SettingsPage.ysms;
    private CheckBox KeepOriginalFiles => SettingsPage.KeepOriginalFiles;
    private ComboBox Cb_PreferredMic => SettingsPage.Cb_PreferredMic;
    private DataGrid DataGrid_MonitoredWindows => SettingsPage.DataGrid_MonitoredWindows;
    private ListBox ListBox_rz => RecordPage.ListBox_rz;
    private TextBlock text_updateLog => NoticePage.text_updateLog;

    public MainWindow()
    {
        InitializeComponent();

        _ = CheckUpdate();

        WindowState = WindowState.Minimized;

        Closing += MainWindow_Closing;

        // SettingsView 的控件在 InitializeComponent 后已存在；事件统一在窗口侧订阅
        SettingsPage.HotkeyTextBox.PreviewKeyDown += HotkeyTextBox_PreviewKeyDown;
        SettingsPage.EndHotkeyTextBox.PreviewKeyDown += EndHotkeyTextBox_PreviewKeyDown;
        SettingsPage.Btn_ChooseSavePath.MouseRightButtonDown += Btn_ChooseSavePath_MouseRightButtonDown;
        SettingsPage.adm.PreviewMouseLeftButtonDown += adm_MouseLeftButtonDown;
        SettingsPage.adm.PreviewMouseLeftButtonUp += adm_MouseLeftButtonUp;
        SettingsPage.adm.PreviewMouseMove += adm_MouseMove;
        SettingsPage.adm.PreviewMouseRightButtonDown += adm_MouseRightButtonDown;
        SettingsPage.Cb_PreferredMic.SelectionChanged += Cb_PreferredMic_OnSelectionChanged;
        SettingsPage.Btn_RefreshPreferredMic.Click += Btn_RefreshPreferredMic_Click;

        RecordPage.ListBox_rz.MouseDoubleClick += ListBox_rz_MouseDoubleClick;
        // CommandBindings 必须在控件侧注册：放到 Window.CommandBindings 会在 XAML 解析阶段
        // 提前询问 CanExecute，那时 ListBox 字段还是 null。
        RecordPage.ListBox_rz.CommandBindings.Add(new CommandBinding(
            ApplicationCommands.Copy, CopyCommand_Executed, CopyCommand_CanExecute));
        AboutPage.IssueLink.RequestNavigate += Hyperlink_RequestNavigate;
        // 订阅启动事件
        Loaded += (sender, e) =>
        {
            // 从组合根取单例：日志、录音、托盘、热键服务在应用启动时已经注册
            var mainViewModel = ((App)Application.Current).Services.GetRequiredService<MainViewModel>();
            var globalVm = ((App)Application.Current).Services.GetRequiredService<GlobalMVVM>();
            var app = App.Current;
            // 设置主窗口的数据上下文
            //Bottom_information_bar.DataContext = app;
            Onlineidentification.DataContext = app;
            Diskoccupancyinformation.DataContext = globalVm;
            // 配置页内部控件：DataGrid 绑 GlobalMVVM，其余控件跟随主窗口 DataContext
            SettingsPage.DataGrid_MonitoredWindows.DataContext = globalVm;
            DataContext = mainViewModel;

            //初始化默认数据
            Hide();
            bool.TryParse(ConfigurationHelper.GetSetting("是否开机自启"), out bool isStartupEnabled);
            bool.TryParse(ConfigurationHelper.GetSetting("是否隐身模式启动"), out bool isStealth);
            HotkeyTextBox.Text = ConfigurationHelper.GetSetting("录音快捷键");

            // 设置结束热键文本显示
            var stopHotkey = ConfigurationHelper.GetSetting("结束录音快捷键");
            EndHotkeyTextBox.Text = !string.IsNullOrEmpty(stopHotkey) ? stopHotkey : "Ctrl + End";

            kjzq.IsChecked = isStartupEnabled;
            ysms.IsChecked = isStealth;

            // 初始化保留独立录音文件复选框
            bool.TryParse(ConfigurationHelper.GetSetting("保留独立录音文件"), out bool isKeepOriginalFiles);
            KeepOriginalFiles.IsChecked = isKeepOriginalFiles;

            // 初始化「优先录音设备」下拉；之后每次切到系统配置页或点“刷新”都会重新扫描
            RefreshPreferredMicOptions();
        };
        // 订阅通知按钮事件
        ToastNotificationManagerCompat.OnActivated += toastArgs =>
        {
            try
            {
                // 解析传递的参数
                var args = ToastArguments.Parse(toastArgs.Argument);

                // 使用 TryGetValue 方法获取 'action' 参数
                if (args.TryGetValue("action", out string actionValue))
                {
                    if (actionValue == "ConfirmGitHubUpdate")
                    {
                        // 新模块（GitHub Releases）触发的更新通知：打开对应 release 的页面
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            var url = args.TryGetValue("url", out var u) && !string.IsNullOrWhiteSpace(u)
                                ? u
                                : GitHubUpdateService.ReleasesPageUrl;
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = url,
                                UseShellExecute = true
                            });
                        });
                    }
                }
                else
                {
                    // 如果没有传递 'action' 参数，处理默认逻辑
                    Debug.WriteLine("没有传递 'action' 参数，执行默认操作,视为没点击任何通知按钮");
                }
            }
            catch (Exception ex)
            {
                // 捕获并记录异常
                Debug.WriteLine("处理 Toast 通知时出现异常: " + ex.Message);
            }
        };

        //后台线程处理一些配置读取提醒等事情
        Task.Run(() =>
        {
            //延迟30秒
            Thread.Sleep(30000);
            //节假日彩蛋提示
            HolidayEastereggtips();
        });
    }


    private static void HolidayEastereggtips()
    {
        //节日彩蛋提示
        var greeter = new HolidayGreeter();
        var (title, message) = greeter.GetGreeting(DateTime.Now);
        if (title == "普通的一天") return;
        title = "今天是 【" + title + "】 哦!";
        NotificationService.ShowNotification(title, message);
    }

    /// <summary>
    /// 检测更新。统一走 GitHub Releases：只比对版本、展示更新说明并跳转下载页，
    /// 不再自动下载/解压/替换进程。自动更新需要可校验的包与回滚机制，
    /// 在补齐 SHA256/签名之前，让用户从 release 页面手动安装是更安全的默认路径。
    /// </summary>
    private async Task CheckUpdate()
    {
        try
        {
            await CheckUpdateGitHub();
        }
        catch (Exception e)
        {
            Debug.WriteLine("[CheckUpdate] 调度异常: " + e);
        }
    }

    // 检测更新 - GitHub Releases：比对版本 + 弹出通知跳转，不做自动下载安装
    private async Task CheckUpdateGitHub()
    {
        try
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            FileVersionInfo fileVersionInfo = FileVersionInfo.GetVersionInfo(assembly.Location);
            var currentVersion = Version.Parse(fileVersionInfo.FileVersion ?? "0.0.0");
            // 用索引器而不是 Resources.Add：Add 遇到同名 key 会抛 ArgumentException，
            // 而这里的外层 catch 只 Debug.WriteLine，异常被吞掉后标题栏就永远停在无版本号的兜底文案上。
            Resources["WindowTitle"] = "通话录音助手 v" + fileVersionInfo.FileVersion;

            var release = await GitHubUpdateService.GetLatestReleaseAsync();
            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                // 拉取失败，按"没有新版本"处理，不打扰用户
                text_updateLog.Text =
                    "\n未能从 GitHub 获取最新版本信息（所有镜像源都失败了）。\n" +
                    "可能原因：网络受限 / DNS 污染 / 防火墙拦截。\n" +
                    "可在 appsettings.json 的 \"GitHub镜像\" 配置项里填上可用的镜像 URL（多个用 | 分隔）。\n";
                logger.Warn("[CheckUpdateGitHub] 获取最新 release 失败（所有源都失败）");
                return;
            }

            var latestVersion = GitHubUpdateService.TryParseTagAsVersion(release.TagName);

            // 用 release body 作为系统公告（面板展示）
            if (!string.IsNullOrWhiteSpace(release.Body))
            {
                text_updateLog.Text = "\n" + release.Body + "\n";
            }
            else
            {
                text_updateLog.Text = "\n当前最新版本：" + release.TagName + "\n";
            }

            if (latestVersion != null && latestVersion > currentVersion)
            {
                try
                {
                    ((App)Application.Current).Services.GetRequiredService<AppState>().HasNewVersion = true;

                    var htmlUrl = string.IsNullOrWhiteSpace(release.HtmlUrl)
                        ? GitHubUpdateService.ReleasesPageUrl
                        : release.HtmlUrl;

                    new ToastContentBuilder()
                        .AddText($"检测到 GitHub 上有新版本：{release.TagName}")
                        .AddText("点击下方按钮前往 release 页面查看并下载")
                        .AddButton(new ToastButton()
                            .SetContent("前往 release 页面")
                            .AddArgument("action", "ConfirmGitHubUpdate")
                            .AddArgument("url", htmlUrl))
                        .AddButton(new ToastButtonDismiss("稍后再说"))
                        .Show();

                    logger.Info($"检测到 GitHub 新版本：{release.TagName}（当前 {currentVersion}），跳转链接：{htmlUrl}");
                }
                catch (Exception e)
                {
                    Debug.WriteLine("[CheckUpdateGitHub] Toast 显示失败: " + e.Message);
                }
            }
            else
            {
                logger.Info($"[CheckUpdateGitHub] 当前已是最新（{currentVersion}），GitHub 最新：{release.TagName}");
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine("[CheckUpdateGitHub] 异常: " + e);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        // 阻止窗口关闭并隐藏窗口
        e.Cancel = true;
        this.Hide();

        // 结束应用程序
        // if (DataContext is MainViewModel viewModel) viewModel.ExitApp(this, null);
    }

    private void adm_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 确保之前的状态已清理
        if (markerWindow != null)
        {
            markerWindow.Close();
            markerWindow = null;
        }

        // 重置拖拽状态
        isDragging = true;
        var element = sender as UIElement;
        if (element != null)
        {
            element.CaptureMouse();
        }

        e.Handled = true;
    }

    private void adm_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (isDragging)
        {
            // 停止拖动
            isDragging = false;
            Mouse.Capture(null);

            // 必须先收掉全屏标记层再处理捕获结果。
            // 之前这里没收尾：MarkerWindow 是 Topmost 的全屏窗口，而关闭它的只有
            // adm_MouseMove（按钮上的 PreviewMouseMove，指针离开按钮就再也不触发）
            // 和右键分支，所以正常左键拖完之后那个黄圈会一直留在屏幕上。
            CloseMarker();

            CaptureWindowInfo();
        }
    }

    /// <summary>收掉拖拽用的全屏标记层。可重复调用。</summary>
    private void CloseMarker()
    {
        if (markerWindow == null) return;

        markerWindow.Close();
        markerWindow = null;
    }

    private void adm_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (isDragging)
        {
            // 完全重置拖拽状态
            isDragging = false;
            var element = sender as UIElement;
            if (element != null)
            {
                element.ReleaseMouseCapture();
            }

            Mouse.Capture(null);
            DragFeedbackLayer.Children.Clear();

            // 关闭标记窗口
            CloseMarker();

            // 强制鼠标状态更新
            e.Handled = true;
        }
    }

    private void CaptureWindowInfo()
    {
        // 获取当前鼠标位置
        Point screenPoint = Control.MousePosition;

        // 获取窗口句柄
        IntPtr hWnd = NativeMethods.WindowFromPoint(screenPoint);

        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        // 获取窗口类名
        StringBuilder className = new StringBuilder(256);
        NativeMethods.GetClassName(hWnd, className, className.Capacity);

        // 获取窗口所属的进程ID
        NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);

        // 拖拽结束时目标进程可能刚好退出：GetProcessById 会抛 ArgumentException，
        // 这里是鼠标事件回调，抛出去就是整个程序的未处理异常（用户只会看到程序闪退）。
        string processNameStr;
        try
        {
            using Process process = Process.GetProcessById((int)processId);
            processNameStr = process.ProcessName.Trim();
        }
        catch (Exception ex)
        {
            logger.Info($"捕获窗口时目标进程已不可用，忽略本次添加: {ex.Message}");
            return;
        }

        // 获取窗口标题
        StringBuilder windowTitle = new StringBuilder(256);
        NativeMethods.GetWindowText(hWnd, windowTitle, windowTitle.Capacity);

        // 验证获取的窗口信息是否有效
        string classNameStr = className.ToString().Trim();
        string windowTitleStr = windowTitle.ToString().Trim();

        if (string.IsNullOrEmpty(classNameStr) || string.IsNullOrEmpty(processNameStr))
        {
            logger.Info("获取到无效的窗口信息，跳过添加");
            return;
        }

        // 过滤：本软件自身窗口（包括子窗口）。如果拖到的是软件自身，提示用户而不写入列表。
        string selfProcessName = Process.GetCurrentProcess().ProcessName;
        if (string.Equals(processNameStr, selfProcessName, StringComparison.OrdinalIgnoreCase)
            || windowTitleStr.Contains("通话录音助手", StringComparison.Ordinal))
        {
            MessageBox.Show(
                "捕获到的是本软件自身的窗口，无法被监控。\n请把光标拖到要监控的第三方通话窗口上再松开按钮。",
                "添加监控窗口",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            logger.Info($"已过滤本软件自身窗口: {processNameStr}, {windowTitleStr}");
            return;
        }

        // 若能读到客户区尺寸，自动填入宽高（长边→Height，短边→Width），便于尺寸检测配置
        int? capturedWidth = null;
        int? capturedHeight = null;
        try
        {
            if (NativeMethods.GetClientRect(hWnd, out NativeMethods.RECT clientRect))
            {
                int clientWidth = clientRect.Right - clientRect.Left;
                int clientHeight = clientRect.Bottom - clientRect.Top;
                if (clientWidth > 0 && clientHeight > 0)
                {
                    capturedWidth = Math.Min(clientWidth, clientHeight);
                    capturedHeight = Math.Max(clientWidth, clientHeight);
                    logger.Info($"捕获窗口 {processNameStr} 客户区尺寸: {capturedWidth}x{capturedHeight}");
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(ex, "读取客户区尺寸失败");
        }

        var item = new MonitoredWindow
        {
            ProcessName = processNameStr,
            ClassName = classNameStr,
            Title = windowTitleStr,
            Width = capturedWidth,
            Height = capturedHeight,
            // 默认开启尺寸检测，用户可在 UI 中取消或调整宽高
            SizeCheckEnabled = capturedWidth.HasValue && capturedHeight.HasValue,
        };

        GlobalMVVM globalVm = ((App)Application.Current).Services.GetRequiredService<GlobalMVVM>();
        if (!globalVm.TryAddMonitoredWindow(item, out _, showDuplicateMessage: true))
        {
            // 重复条目由 TryAddMonitoredWindow 内部提示，这里直接返回
            return;
        }

        // 选中新增项便于用户编辑
        if (DataGrid_MonitoredWindows != null)
        {
            DataGrid_MonitoredWindows.SelectedItem = item;
            DataGrid_MonitoredWindows.ScrollIntoView(item);
        }

        logger.Info($"已添加监控窗口: {item.DisplayName}");
    }

    private void adm_MouseMove(object sender, MouseEventArgs e)
    {
        if (isDragging && e.LeftButton == MouseButtonState.Pressed)
        {
            // 获取全局鼠标位置
            var screenPos = Control.MousePosition;

            // 创建或更新全屏标记窗口
            if (markerWindow == null)
            {
                markerWindow = new MarkerWindow();
                markerWindow.Show();
            }

            // 更新标记位置
            markerWindow.UpdatePosition(screenPos.X, screenPos.Y);
        }
        else if (markerWindow != null)
        {
            CloseMarker();
        }
    }

    private void CopyCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        // ListBox_rz 可能还是 null：CommandManager 会在 XAML 解析过程中就来问一次 CanExecute，
        // 而页头按钮在文档顺序上排在列表之前。解引用字段而不是 e.Source，就是为了这个守卫必须存在。
        e.CanExecute = ListBox_rz?.SelectedItems.Count > 0;
    }

    private void CopyCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (ListBox_rz is null)
        {
            e.Handled = true;
            return;
        }

        var selectedItems = ListBox_rz.SelectedItems;
        var sb = new StringBuilder();

        foreach (var item in selectedItems)
        {
            sb.AppendLine(item.ToString());
        }

        Clipboard.SetText(sb.ToString());
    }

    private void ListBox_rz_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 获取当前选中的项
        string? selectedItem = ListBox_rz.SelectedItem as string;
        if (selectedItem != null)
        {
            // 优先使用用户在设置中选择的录音保存路径，避免双击日志时打开了软件默认目录
            string? openPath = (DataContext as MainViewModel)?.RecordingSavePath;

            // 路径为空或不存在时，回退到软件默认的录音目录，保证功能始终可用
            if (string.IsNullOrWhiteSpace(openPath) || !Directory.Exists(openPath))
            {
                openPath = FileUtil.当前文件目录 + "Recordings";
            }

            //打开文件夹
            Process.Start("explorer.exe", openPath);
        }
    }

    // 音频格式的持久化由 MainViewModel.OnSelectedFormatChanged → RecordingService.SelectedFormat 统一处理。
    // 这里以前还有一个 SelectionChanged 直接写配置的处理器：用户在"正在录音"提示里点取消时，
    // 它仍会把取消掉的值写进 appsettings.json，导致界面/配置/实际三边不一致，故删除。

    /// <summary>"优先录音设备"下拉的一项：Value 存入配置，Display 显示给用户。</summary>
    private sealed class PreferredMicOption
    {
        public string Value { get; init; } = "";
        public string Display { get; init; } = "";
    }

    /// <summary>初始化/刷新下拉列表期间不把选择写回配置，否则一次刷新就会把已保存的离线设备改成"自动"</summary>
    private bool _preferredMicLoading;
    private bool _preferredMicLoaded;

    /// <summary>连续刷新时只让最后一次扫描结果落地（扫描在后台跑，可能乱序返回）</summary>
    private int _preferredMicRefreshVersion;

    /// <summary>配置值里"物理设备名"和"端点显示名"的分隔符，必须与 Recorder.PreferredDeviceSeparator 一致</summary>
    private const string PreferredMicSeparator = "||";

    /// <summary>
    /// 重新扫描当前可用的录音设备并填入下拉框。
    /// 每次刷新都重新枚举：蓝牙耳机回切后端点 ID 和显示名都会变，缓存一份列表会选不到设备。
    /// 枚举会激活每个端点的 IAudioClient，端点状态差时要几百毫秒，绝不能放在 UI 线程上做。
    /// </summary>
    private void RefreshPreferredMicOptions()
    {
        if (Cb_PreferredMic is null) return;

        string saved = ConfigurationHelper.GetSetting("优先录音设备");
        if (string.IsNullOrWhiteSpace(saved) || saved == "NULL") saved = "";

        int version = ++_preferredMicRefreshVersion;
        Cb_PreferredMic.IsEnabled = false;

        _ = Task.Run(() =>
        {
            List<AudioEndpointInfo> endpoints;
            try
            {
                endpoints = AudioDeviceScanner.ActiveCaptureEndpoints();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "枚举录音设备失败(优先录音设备列表)");
                endpoints = new List<AudioEndpointInfo>();
            }

            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                if (version != _preferredMicRefreshVersion) return;
                ApplyPreferredMicOptions(saved, endpoints);
            });
        });
    }

    /// <summary>把后台扫描结果填进下拉框（UI 线程）</summary>
    private void ApplyPreferredMicOptions(string saved, List<AudioEndpointInfo> endpoints)
    {
        if (Cb_PreferredMic is null) return;

        var options = new List<PreferredMicOption>
        {
            new() { Value = "", Display = "自动（跟随系统默认）" }
        };

        try
        {
            foreach (var info in endpoints)
            {
                // 存"设备名||端点名"：同一物理设备上的麦克风/立体声混音/线路输入靠端点名区分；
                // 蓝牙回切后端点名变了，Recorder 会退回按设备名找回重建后的新端点。
                string device = string.IsNullOrWhiteSpace(info.DeviceName) ? info.FriendlyName : info.DeviceName;
                string name = string.IsNullOrWhiteSpace(info.FriendlyName) ? device : info.FriendlyName;
                if (string.IsNullOrWhiteSpace(device) && string.IsNullOrWhiteSpace(name)) continue;

                string value = device + PreferredMicSeparator + name;
                if (options.Any(o => string.Equals(o.Value, value, StringComparison.OrdinalIgnoreCase))) continue;

                string display = name + (info.IsBluetooth ? " [蓝牙]" : "");
                // 不同物理设备也可能报到同一个端点名：重名时带上设备名，避免用户分不清选哪个
                if (options.Any(o => string.Equals(o.Display, display, StringComparison.Ordinal)))
                    display += $"（{device}）";
                options.Add(new PreferredMicOption { Value = value, Display = display });
            }
        }
        catch (Exception ex)
        {
            logger.Warn(ex, "枚举录音设备失败(优先录音设备列表)");
        }

        if (saved.Length > 0 && !options.Any(o => OptionMatchesSaved(o.Value, saved)))
        {
            // 已保存的设备当前不在线：保留一项，不能因为刷新一次就把用户的选择悄悄清掉
            options.Add(new PreferredMicOption
            {
                Value = saved,
                Display = saved.Replace(PreferredMicSeparator, " / ") + "（当前未连接）"
            });
        }

        _preferredMicLoading = true;
        try
        {
            Cb_PreferredMic.ItemsSource = options;
            Cb_PreferredMic.SelectedItem =
                options.FirstOrDefault(o => string.Equals(o.Value, saved, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault(o => OptionMatchesSaved(o.Value, saved))
                ?? options[0];
        }
        finally
        {
            _preferredMicLoading = false;
            Cb_PreferredMic.IsEnabled = true;
        }

        _preferredMicLoaded = true;
    }

    /// <summary>
    /// 保存值是否命中某个下拉项。兼容老配置（只存物理设备名或端点显示名）
    /// 与删除设备后仍保留的旧选中项。
    /// </summary>
    private static bool OptionMatchesSaved(string optionValue, string saved)
    {
        if (string.IsNullOrEmpty(saved)) return false;
        if (string.Equals(optionValue, saved, StringComparison.OrdinalIgnoreCase)) return true;

        int index = optionValue.IndexOf(PreferredMicSeparator, StringComparison.Ordinal);
        if (index <= 0) return false;

        return string.Equals(optionValue.Substring(0, index), saved, StringComparison.OrdinalIgnoreCase)
               || string.Equals(optionValue.Substring(index + PreferredMicSeparator.Length), saved,
                   StringComparison.OrdinalIgnoreCase);
    }

    private void Cb_PreferredMic_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_preferredMicLoaded || _preferredMicLoading) return;
        if (Cb_PreferredMic.SelectedItem is not PreferredMicOption option) return;

        try
        {
            ConfigurationHelper.SetSetting("优先录音设备", option.Value);
            string message = option.Value.Length == 0
                ? "优先录音设备已改为自动（跟随系统默认）"
                : $"已指定优先录音设备: {option.Value.Replace(PreferredMicSeparator, " / ")}（下一通电话生效）";
            ((App)Application.Current).Services.GetService<Logms>()?.LogMessage(message, "设置");
            logger.Info("[设置] " + message);
        }
        catch (Exception ex)
        {
            logger.Warn(ex, "保存优先录音设备失败");
        }
    }

    private void Btn_RefreshPreferredMic_Click(object sender, RoutedEventArgs e)
    {
        RefreshPreferredMicOptions();
    }

    private void Btn_ChooseSavePath_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 右键重置为软件根目录下的默认保存路径，避免触发左键的 ChooseSavePathCommand
        if (DataContext is MainViewModel viewModel && viewModel.ResetSavePathCommand.CanExecute(null))
        {
            viewModel.ResetSavePathCommand.Execute(null);
        }
        e.Handled = true;
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        // 调用系统默认邮件客户端
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
        {
            UseShellExecute = true // 必须设置为 true（.NET Core/5+ 要求）
        });
        e.Handled = true; // 标记事件已处理
    }

    /// <summary>
    /// 从键盘事件构造快捷键定义。仅按下修饰键时返回 false，让输入框继续等待主键。
    /// Alt 组合键在 WPF 里会以 Key.System 上报，实际主键在 SystemKey 上。
    /// </summary>
    private static bool TryBuildHotkey(KeyEventArgs e, out HotkeyDefinition definition)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        // 只按了修饰键：继续等待用户按主键
        if (key is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin)
        {
            definition = new HotkeyDefinition(Keys.None);
            return false;
        }

        Keys pressedKey = (Keys)KeyInterop.VirtualKeyFromKey(key);
        bool isCtrlPressed = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);
        bool isAltPressed = Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
        bool isShiftPressed = Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);
        bool isWinPressed = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);

        definition = new HotkeyDefinition(pressedKey, isCtrlPressed, isAltPressed, isShiftPressed, isWinPressed);
        return definition.IsValid;
    }

    private void HotkeyTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!TryBuildHotkey(e, out HotkeyDefinition definition)) return;

        // 产品约束：录音启动键不允许 Ctrl 前缀，避免和常用编辑快捷键冲突
        if (definition.Ctrl)
        {
            MessageBox.Show("录音快捷键不能以Ctrl作为前缀，请选择其他按键", "快捷键设置");
            e.Handled = true;
            return;
        }

        HotkeyTextBox.Text = definition.ToString();

        // 注册失败时把界面拨回仍生效的旧值，避免“显示新键、实际旧键”
        if (DataContext is MainViewModel viewModel && !viewModel.SetHotkey(definition))
        {
            HotkeyTextBox.Text = ConfigurationHelper.GetSetting("录音快捷键");
        }

        e.Handled = true;
    }

    private void EndHotkeyTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!TryBuildHotkey(e, out HotkeyDefinition definition)) return;

        EndHotkeyTextBox.Text = definition.ToString();

        if (DataContext is MainViewModel viewModel && !viewModel.SetStopHotkey(definition))
        {
            EndHotkeyTextBox.Text = ConfigurationHelper.GetSetting("结束录音快捷键");
        }

        e.Handled = true;
    }

    // private void Loglevel_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    // {
    //     Utils.SetGlobalLogLevel(Loglevel.SelectedItem);
    // }
}