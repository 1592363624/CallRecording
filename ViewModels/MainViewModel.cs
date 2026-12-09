using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CallRecording.Models;
using CallRecording.Services;
using CallRecording.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MySharedProject;
using MySharedProject.Model;
using NLog;
using static CallRecording.Models.Recorder;
using Application = System.Windows.Application;
using File = System.IO.File;

namespace CallRecording.ViewModels
{
    public partial class MainViewModel : ObservableObject, IDisposable
    {
        private static readonly Logger logger = LogManager.GetCurrentClassLogger();

        private readonly Logms _logms;
        private readonly TrayIconManager _trayIconManager;
        private readonly RecordingService _recordingService;
        private readonly HotkeyService _hotkeyService;
        private readonly GlobalMVVM _globalVm;
        private readonly DiagnosticBundleService _diagnostics;
        private readonly RecordingRetentionService _retention;
        private readonly IDialogService _dialogs;
        private WindowMonitorService _windowMonitorService;
        private readonly DispatcherTimer _monitorRefreshTimer;

        /// <summary>
        /// 本次录音是被哪个通话窗口触发的。IntPtr.Zero 表示这是快捷键手动开的，看门狗不碰。
        /// </summary>
        private IntPtr _watchdogCallHwnd = IntPtr.Zero;
        private int _watchdogStrikes;
        /// <summary>连续多少次判定窗口已消失才收尾；配置「通话看门狗判定次数」，避免换小窗时误杀</summary>
        private int _callWatchdogRequiredStrikes = 2;
        private readonly DispatcherTimer _callWatchdogTimer;

        /// <summary>补扫代次：监控配置重建后，之前那次后台补扫的结果不再当作有效</summary>
        private volatile int _monitorSeedGeneration;

        /// <summary>把界面选项拨回服务实际格式时，不重复触发"正在录音，是否停止"的对话框</summary>
        private bool _restoringFormat;

        [ObservableProperty] private string _recordingSavePath = string.Empty;
        [ObservableProperty] public AudioFormat _selectedFormat;
        [ObservableProperty] private bool _isKeepOriginalFiles;
        private bool _disposed = false;

        /// <summary>
        /// 「端点丢失时改用其他录音设备」：录音侧真正读的键名（Recorder.AllowAlternativeCaptureDevice）。
        /// 这个开关以前只存在于 appsettings.json 里，界面上根本没有入口 ——
        /// 而蓝牙多点耳机回切后最常见的故障就是"耳机的采集端点没了"，能不能继续录音正好取决于它。
        /// </summary>
        private const string AlternativeMicKey = "端点丢失时改用其他录音设备";

        /// <summary>配置读回界面之前的赋值不算"用户改设置"，不能顺手把配置重写一遍</summary>
        private bool _settingsLoaded;

        [ObservableProperty] private bool _isAlternativeMic;

        public MainViewModel(
            Logms logms,
            ObservableCollection<string> logs,
            TrayIconManager trayIconManager,
            RecordingService recordingService,
            HotkeyService hotkeyService,
            GlobalMVVM globalVm,
            DiagnosticBundleService diagnostics,
            RecordingRetentionService retention,
            IDialogService dialogs)
        {
            _logms = logms;
            Logs = logs;
            _trayIconManager = trayIconManager;
            _recordingService = recordingService;
            _hotkeyService = hotkeyService;
            _globalVm = globalVm;
            _diagnostics = diagnostics;
            _retention = retention;
            _dialogs = dialogs;

            // 读取并应用日志等级配置
            // 兜底必须是 Info 而不是 Off：老代码在配置里没有 LogLevel 这一键时（新装/老安装都是这种）
            // 会把 NLog 的所有规则全部禁用，结果整个日志文件一个字都没有 ——
            // 排查蓝牙回切这种故障靠的就是那份日志，"默认不记日志"等于把唯一能定位问题的证据关在门外。
            // （GlobalMVVM 里这个属性的默认值本来就是 Info，两处不一致也是这里在覆盖它。）
            try
            {
                string logLevelStr = ConfigurationHelper.GetSetting("LogLevel");
                if (!string.IsNullOrEmpty(logLevelStr) && logLevelStr != "NULL")
                {
                    SelectedLogLevel = LogLevel.FromString(logLevelStr);
                }
                else
                {
                    SelectedLogLevel = LogLevel.Info;
                }
            }
            catch
            {
                SelectedLogLevel = LogLevel.Info;
            }

            Utils.SetGlobalLogLevel(SelectedLogLevel);
            if (SelectedLogLevel.Ordinal > LogLevel.Info.Ordinal)
            {
                // 等级调高是用户自己的选择，但界面必须说清楚代价：
                // 端点变化、收尾释放、补扫这些详细诊断是按 Info 写的，调高后就不进文件了。
                _logms.LogMessage(
                    $"当前日志等级={SelectedLogLevel}：详细诊断（音频设备事件、收尾释放、补扫结果等）不会写入日志文件。" +
                    "如需排查录音问题，请把日志等级设为 Info", "系统设置");
            }

            AudioFormats = new List<AudioFormat>
            {
                AudioFormat.MP3,
                AudioFormat.WAV
            };

            // 保存目录统一由 RecordingService.LoadSettings 解析：这里绝不能像旧写法那样
            // "程序目录下 Recordings 不存在就创建并改写 OutputDirectory" —— 那会在换目录安装
            // 新版本时把用户已经选好的保存路径无声覆盖，而且发生在服务读取配置之前，修都修不回来。
            // 路径解析完成后（下面创建 RecordingService 处）再把最终生效值同步给界面。

            try
            {
                NotificationService.ShowNotification("通话录音助手正在后台运行", "点击此处可提前关闭通知!");
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"启动通知发送失败: {ex.Message}", "警告(不影响使用)");
            }

            bool.TryParse(ConfigurationHelper.GetSetting("是否隐身模式启动"), out bool isStealth);

            _trayIconManager.SetupTrayIcon(isStealth, ShowApp, ExitApp);

            // 看门狗要先于窗口监控建立：补扫出来的通话窗口会立刻走 OnWindowCreated
            _callWatchdogTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(500, GetIntSetting("通话看门狗间隔毫秒", 2000)))
            };
            _callWatchdogRequiredStrikes = Math.Max(1, GetIntSetting("通话看门狗判定次数", 2));
            _callWatchdogTimer.Tick += OnCallWatchdogTick;

            InitializeWindowMonitorService();
            _monitorRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _monitorRefreshTimer.Tick += OnMonitorRefreshTimerTick;
            GlobalMVVM.MonitorConfigChanged += OnMonitorConfigChanged;
            Utils.软件启动次数add();
            _logms.LogMessage($"欢迎使用通话录音助手( ＾∀＾）／欢迎＼( ＾∀＾）", "通知");

            // 用服务解析后的"本次实际生效路径"初始化界面：保存目录回退（U盘/网络盘离线）时
            // 界面显示、打开文件夹都必须跟着走，不能还显示配置里的旧路径。
            RecordingSavePath = _recordingService.RecordingSavePath;
            _recordingService.RecordingStarted += OnRecordingStarted;
            _recordingService.RecordingStopped += OnRecordingStopped;
            _recordingService.RecordingDegraded += OnRecordingDegraded;
            _recordingService.EndpointHeldHint += OnEndpointHeldHint;
            // 延迟启动的失败没有 out 参数可拿，统一走这个事件
            _recordingService.RecordingStartFailed += OnRecordingStartFailed;

            Application.Current.Dispatcher.Invoke(() =>
            {
                SelectedFormat = ConfigurationHelper.GetSetting("音频格式") == "MP3"
                    ? AudioFormat.MP3
                    : AudioFormat.WAV;
            });

            bool.TryParse(ConfigurationHelper.GetSetting("保留独立录音文件"), out bool isKeepOriginalFiles);
            IsKeepOriginalFiles = isKeepOriginalFiles;

            // 和 Recorder 的默认值保持一致：这一键缺失（老配置、或 ConfigurationHelper 写进去的 "NULL"）时按"关"走
            bool.TryParse(ConfigurationHelper.GetSetting(AlternativeMicKey), out bool isAlternativeMic);
            IsAlternativeMic = isAlternativeMic;

            _globalVm.GetDiskInFo();

            _hotkeyService.OnHotkeyPressed += OnHotkeyPressed;
            _hotkeyService.OnStopHotkeyPressed += OnStopRecordingHotkey;
            _settingsLoaded = true;
        }

        /// <summary>
        /// 界面上这个开关一按就要落盘：录音侧每次开设备都重新读它（没有缓存），
        /// 所以用户打开之后下一通电话就生效，不需要重启软件 —— 现场最怕的正是"改完还得重启"。
        /// </summary>
        partial void OnIsAlternativeMicChanged(bool value)
        {
            if (!_settingsLoaded) return;

            try
            {
                ConfigurationHelper.SetSetting(AlternativeMicKey, value ? "True" : "False");
                _logms.LogMessage(
                    $"已{(value ? "打开" : "关闭")}「端点丢失时改用其他录音设备」：默认麦克风端点不可用时" +
                    (value ? "改用电脑上其他可用的录音设备继续录音" : "不改用其他设备，本次只录对方声音"),
                    "设置");
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"保存「端点丢失时改用其他录音设备」失败(本次不生效): {ex.Message}", "设置");
            }
        }

        private void OnRecordingStarted(object sender, EventArgs e)
        {
            Application.Current.Dispatcher.InvokeAsync(() => { _trayIconManager.StartBlinking(); });
        }

        private void OnRecordingStopped(object sender, EventArgs e)
        {
            // 状态字段都在 UI 线程上改：本事件来自收尾后台线程，而看门狗 tick/窗口事件都在 UI 线程。
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                // 只有"看门狗盯的那个窗口确实已经没了"才退场。
                // 连打两通时，上一通的收尾事件可能晚于下一通的窗口创建/开始，
                // 按事件无条件清会把新一通的看门狗直接关掉（结束事件丢失时就再也停不下来）。
                bool windowStillThere = _watchdogCallHwnd != IntPtr.Zero
                    && (WindowMonitor.WindowIsVisible(_watchdogCallHwnd)
                        || _windowMonitorService?.AnyTrackedCallWindowAlive(_watchdogCallHwnd) == true);
                if (!windowStillThere)
                {
                    _watchdogCallHwnd = IntPtr.Zero;
                    _watchdogStrikes = 0;
                    _callWatchdogTimer?.Stop();
                }

                // 连打两通时上一通的收尾事件可能晚于下一通开始：这时不能把新一通的闪烁关掉
                if (!_recordingService.IsRecording())
                    _trayIconManager.StopBlinking();
                _globalVm.GetDiskInFo();
                // 录音结束后按配置执行一次保留策略（默认关闭；只处理输出根目录的通话录音）
                _retention.ApplyFromSettings(_recordingService.RecordingSavePath);
            });
        }

        private void OnHotkeyPressed()
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                // 启动失败时不进入"录音中"状态，并通过通知告知用户具体原因
                if (!_recordingService.ToggleRecording(out string error))
                {
                    ShowRecordingFailedNotification(error);
                }
            });
        }

        /// <summary>延迟启动（通话窗口触发）最终失败：没有 out 参数可拿，只能靠这个事件提示</summary>
        private void OnRecordingStartFailed(object? sender, string errorMessage)
        {
            Application.Current.Dispatcher.InvokeAsync(() => ShowRecordingFailedNotification(errorMessage));
        }

        /// <summary>录音启动失败：把具体原因同时写进日志和通知，避免用户只看到"没录上"</summary>
        private void ShowRecordingFailedNotification(string errorMessage)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(errorMessage)) errorMessage = "未知原因，请查看日志";
                _logms.LogError($"录音启动失败: {errorMessage}", "录音");
                NotificationService.ShowNotification("录音启动失败", $"{errorMessage}\n详细信息请查看程序目录 logs 文件夹中的日志");
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"失败通知发送异常: {ex.Message}", "录音");
            }
        }

        /// <summary>录音过程中的降级提示（例如只录到本端声音）</summary>
        private void OnRecordingDegraded(object? sender, string message)
        {
            try
            {
                _logms.LogWarning($"录音已降级: {message}", "录音");
                NotificationService.ShowNotification("录音范围提示", message);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"降级通知发送异常: {ex.Message}", "录音");
            }
        }

        /// <summary>
        /// 挂断后有一路采集端点没立刻放开。这不是录音失败（成品已经落盘），说的是"耳机什么时候回到电脑"：
        /// 不说出来，用户只会觉得"助手一打电话就把耳机卡住"，然后去拔耳机、重启程序 —— 正是那份反馈里的现象。
        /// </summary>
        private void OnEndpointHeldHint(object? sender, string message)
        {
            try
            {
                _logms.LogWarning($"端点未立即释放提示: {message}", "录音");
                NotificationService.ShowNotification("耳机通道提示", message);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"耳机通道提示发送异常: {ex.Message}", "录音");
            }
        }

        private void OnStopRecordingHotkey()
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                // 这里原来先判一次 IsRecording() 再转停止 —— 而"正在开采集设备"那几秒（实测 2~3 秒，
                // 端点被占用/上一通还没放开时更久）IsRecording() 是 false，
                // 于是快捷键按下去什么都没发生，而那一通随后 BeginSession 成功，变成没人能停的录音：
                // 麦克风一直被占，正是用户反馈里"助手和微信冲突、关掉重开也不解决"的形状之一。
                // 要不要转停止由 RecordingService.StopRecording 自己判断（它同时看 在录/正在建立/正在收尾）。
                _recordingService.StopRecording();
            });
        }

        public List<AudioFormat> AudioFormats { get; }

        public ObservableCollection<LogLevel> AvailableLogLevels { get; } =
            new ObservableCollection<LogLevel>
            {
                LogLevel.Off,
                LogLevel.Info,
                LogLevel.Debug
            };

        [ObservableProperty] private LogLevel selectedLogLevel = LogLevel.Off;

        partial void OnSelectedLogLevelChanged(LogLevel value)
        {
            Utils.SetGlobalLogLevel(value);
            ConfigurationHelper.SetSetting("LogLevel", value.Name);
            _logms.LogMessage($"日志等级已切换,当前日志等级: " + value, "系统设置");
        }

        public ObservableCollection<string> Logs { get; }

        /// <summary>
        /// 共享的日志写入器。绑定的是应用级单例，其它页面通过组合根取同一个实例。
        /// </summary>
        public Logms LogService => _logms;

        [RelayCommand]
        private void OpenAudioManager()
        {
            var managerWindow = new AudioManagerWindow();
            var managerViewModel = new AudioManagerViewModel(_logms, _dialogs);
            managerWindow.DataContext = managerViewModel;
            managerWindow.Show();
        }

        /// <summary>
        /// 导出诊断包（日志 + 脱敏配置 + 环境摘要），并打开所在目录。
        /// 用户反馈“录不上/没声音”时，这一份比来回追问窗口标题、设备名有效得多。
        /// </summary>
        [RelayCommand]
        private async Task ExportDiagnostics()
        {
            try
            {
                // 日志可能较大，压缩放后台，避免点按钮时界面卡住
                string path = await Task.Run(() => _diagnostics.CreateBundle());
                NotificationService.ShowNotification("诊断包已导出", path);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                _logms.LogError($"导出诊断包失败: {ex.Message}", "诊断", ex);
                NotificationService.ShowNotification("导出诊断包失败", ex.Message);
            }
        }

        [RelayCommand]
        private void ChooseSavePath()
        {
            string? selected = _dialogs.ChooseFolder("选择录音文件保存位置", RecordingSavePath);
            if (string.IsNullOrWhiteSpace(selected)) return;

            RecordingSavePath = selected;
            _recordingService.RecordingSavePath = selected;
            _logms.LogMessage($"录音文件保存位置已设置为: {RecordingSavePath}", "设置");
        }

        [RelayCommand]
        private void ResetSavePath()
        {
            // 重置为软件根目录下的默认录音目录（与 RecordingService 启动时的回退值一致）
            string defaultDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings");
            try
            {
                if (!Directory.Exists(defaultDir))
                {
                    Directory.CreateDirectory(defaultDir);
                }
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"创建默认目录失败: {ex.Message}", "警告(不影响使用)");
                return;
            }

            RecordingSavePath = defaultDir;
            ConfigurationHelper.SetSetting("OutputDirectory", RecordingSavePath);
            _recordingService.RecordingSavePath = defaultDir;
            _globalVm.GetDiskInFo();
            _logms.LogMessage($"录音文件保存位置已重置为默认目录: {RecordingSavePath}", "设置");
        }

        [RelayCommand]
        private void ClearLogs()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                Logs.Clear();
                _logms.LogMessage("日志已清除。", "设置");
            });
        }

        [RelayCommand]
        private void Startup()
        {
            bool.TryParse(ConfigurationHelper.GetSetting("是否开机自启"), out bool isStartupEnabled);

            isStartupEnabled = !isStartupEnabled;
            ConfigurationHelper.SetSetting("是否开机自启", isStartupEnabled.ToString());

            string startupFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            string shortcutPath = Path.Combine(startupFolderPath, "CallRecording.lnk");
            using var currentProcess = Process.GetCurrentProcess();
            string? appPath = currentProcess.MainModule?.FileName;
            if (string.IsNullOrEmpty(appPath))
            {
                _dialogs.ShowInfo("无法获取当前程序路径，开机自启设置未生效", "开机自启");
                return;
            }

            if (isStartupEnabled)
            {
                CreateShortcut(shortcutPath, appPath);
                _dialogs.ShowInfo("设置开机自启成功", "开机自启");
            }
            else
            {
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                }

                _dialogs.ShowInfo("取消开机自启成功", "开机自启");
            }
        }

        [RelayCommand]
        private void Stealth()
        {
            bool.TryParse(ConfigurationHelper.GetSetting("是否隐身模式启动"), out bool isStealth);

            isStealth = !isStealth;
            ConfigurationHelper.SetSetting("是否隐身模式启动", isStealth.ToString());

            if (isStealth)
            {
                _dialogs.ShowInfo("设置隐身模式启动成功,重启软件即可完全隐藏软件,不会显示系统托盘图标", "隐身模式");
            }
            else
            {
                _dialogs.ShowInfo("取消隐身模式启动成功,下次启动将会显示系统托盘图标", "隐身模式");
            }
        }

        [RelayCommand]
        private void KeepOriginalFiles()
        {
            IsKeepOriginalFiles = !IsKeepOriginalFiles;
            _recordingService.IsKeepOriginalFiles = IsKeepOriginalFiles;

            if (IsKeepOriginalFiles)
            {
                _logms.LogMessage("已启用保留独立录音文件功能", "设置");
            }
            else
            {
                _logms.LogMessage("已禁用保留独立录音文件功能", "设置");
            }
        }

        private void CreateShortcut(string shortcutPath, string targetPath)
        {
            dynamic shell = null;
            dynamic shortcut = null;
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                shell = Activator.CreateInstance(shellType);
                shortcut = shell.CreateShortcut(shortcutPath);
                shortcut.Description = "CallRecording 开机自启";
                shortcut.TargetPath = targetPath;
                shortcut.WorkingDirectory = Path.GetDirectoryName(targetPath);
                shortcut.Save();
            }
            catch (Exception ex)
            {
                _logms?.LogMessage($"创建快捷方式失败: {ex.Message}", "错误");
            }
            finally
            {
                if (shortcut != null) Marshal.ReleaseComObject(shortcut);
                if (shell != null) Marshal.ReleaseComObject(shell);
            }
        }

        private void ShowApp(object sender, EventArgs e)
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                Window? window = Application.Current?.MainWindow;
                if (window == null) return;
                window.Show();
                window.WindowState = WindowState.Normal;
                window.Activate();
            });
        }

        /// <summary>
        /// 托盘退出入口。录音收尾（混音/转码）在后台线程，直接 Shutdown 会把最后一通录音截断，
        /// 所以这里先有界等待收尾完成，再释放服务并退出；超时只提示，不无限阻塞用户退出。
        /// </summary>
        public async void ExitApp(object sender, EventArgs e)
        {
            try
            {
                int waitMs = Math.Max(1000, GetIntSetting("退出等待收尾毫秒", 15000));
                bool finished = await _recordingService.ShutdownAsync(TimeSpan.FromMilliseconds(waitMs));
                if (!finished)
                {
                    _logms.LogWarning(
                        $"退出前等待录音收尾超过 {waitMs}ms，收尾仍在后台继续；如果最后一通录音不完整，请查看日志",
                        "系统");
                    NotificationService.ShowNotification("正在退出", "录音收尾还没完成，程序将先退出；请稍后检查录音目录。");
                }
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"退出前等待录音收尾失败: {ex.Message}", "系统");
            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                _logms.LogMessage("退出应用程序。", "系统");
                Dispose();
                Application.Current.Shutdown();
            });
        }

        private void InitializeWindowMonitorService()
        {
            // 确保 GlobalMVVM 已加载监控窗口列表（首次启动时 MainViewModel 早于 Loaded 执行）
            _globalVm.LoadMonitoredWindows();

            if (_windowMonitorService != null)
            {
                // 已经有一个在跑：走更新路径，既能把在途通话窗口的跟踪交接给新的底层监听，
                // 也不会把旧实例的钩子漏在那里（换掉字段引用不等于卸载钩子）。
                _windowMonitorService.UpdateMonitoredWindows(_globalVm.MonitoredWindows);
            }
            else
            {
                _windowMonitorService = new WindowMonitorService(_logms, _globalVm.MonitoredWindows);
                _windowMonitorService.WindowCreated += OnWindowCreated;
                _windowMonitorService.WindowDestroyed += OnWindowDestroyed;
            }

            // 订阅完之后补扫一次：通话正在进行中时重启助手，那个通话窗口不是"现在"创建的，
            // 钩子永远不会报，不补扫这通电话就只能手按快捷键。副作用由 StartRecording 的幂等挡掉。
            // 补扫要枚举所有可见顶层窗口 + 逐窗读进程/标题，放到后台做：
            // 慢机器或窗口很多时不该把启动/切换设置页卡在 UI 线程上。
            var monitor = _windowMonitorService;
            int generation = ++_monitorSeedGeneration;
            _ = Task.Run(() =>
            {
                try
                {
                    int seeded = monitor.SeedExistingCallWindows();
                    if (generation != _monitorSeedGeneration) return;
                    if (seeded > 0)
                    {
                        _logms?.LogMessage($"启动时补扫到 {seeded} 个已存在的通话窗口，按新通话处理", "系统");
                    }
                }
                catch (Exception ex)
                {
                    _logms?.LogWarning($"补扫已存在通话窗口失败(不影响后续事件监听): {ex.Message}", "系统");
                }
            });
        }

        private void OnWindowCreated(object sender, IntPtr hwnd)
        {
            // 正常钩子路径本来就在 UI 线程：直接处理，避免多一次派发后与紧随其后的
            // DESTROY 事件乱序（那会让一个已经结束的通话又被延迟启动一次）。
            // 补扫在后台线程：只有那种情况才切回 UI 线程。
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            if (dispatcher.CheckAccess())
            {
                HandleWindowCreatedOnUi(hwnd);
                return;
            }

            dispatcher.InvokeAsync(() => HandleWindowCreatedOnUi(hwnd));
        }

        /// <summary>在 UI 线程上记录通话窗口并请求延迟启动录音</summary>
        private void HandleWindowCreatedOnUi(IntPtr hwnd)
        {
            // 记下"这通录音是被哪个窗口触发的"，看门狗才知道该盯谁
            _watchdogCallHwnd = hwnd;
            _watchdogStrikes = 0;
            _callWatchdogTimer?.Start();

            string processName = GetProcessNameFromHwnd(hwnd);
            string title = GetWindowTitleFromHwnd(hwnd);
            // 通话窗口刚出现时，通话软件正在初始化它自己的音频端点；
            // 这里立刻去开麦克风会和它抢同一个蓝牙免提端点，抢输了就是"录音没启动 + 通话双端无声"。
            // 交给 RecordingService 延迟一会儿再开，最终失败通过 RecordingStartFailed 通知用户。
            _recordingService.StartRecordingFromCallWindow(processName + "_" + title);
        }

        private void OnWindowDestroyed(object sender, IntPtr hwnd)
        {
            // 微信系通话窗口经常成对/接力出现（主窗 + 小窗、悬浮窗，或切窗口时先隐藏一个再冒一个新句柄）。
            // 钩子只在窗口出现那一次发 CREATE，所以只要还有别的已登记通话窗口活着，这一通就还没结束：
            // 此刻停录，后半段永远录不上（没有新 CREATE 会把它捡回来）。
            var survivor = _windowMonitorService?.SurvivingCallWindowAfter(hwnd);
            if (survivor != null && survivor.Value != hwnd)
            {
                // 看门狗改挂到还活着的那个句柄上，别退场
                _watchdogCallHwnd = survivor.Value;
                _watchdogStrikes = 0;
                _callWatchdogTimer?.Start();
                _logms?.LogDetail($"通话窗口已结束一个，但仍有 {survivor.Value} 被认作通话窗口，继续录音不收尾", "系统");
                return;
            }

            // 正常结束路径到了，看门狗退场
            _watchdogCallHwnd = IntPtr.Zero;
            _watchdogStrikes = 0;
            _callWatchdogTimer?.Stop();

            Application.Current.Dispatcher.InvokeAsync(() => { _recordingService.StopRecording(); });
        }

        /// <summary>读整数配置；缺失/非法一律回落默认值，配置问题绝不能影响录音</summary>
        private static int GetIntSetting(string key, int defaultValue)
        {
            return SettingsReader.GetInt(key, defaultValue);
        }

        /// <summary>
        /// 结束事件丢失时的兜底：录音还在、但触发它的那个通话窗口（以及任何被认作通话窗口的句柄）
        /// 都不存在了，就按"通话已结束"收尾。
        /// 需要它是因为"停不下来的录音"比"少录一段"伤害大得多：麦克风一直被助手占着，
        /// 下一通电话就会和微信抢同一个蓝牙免提端点，而 ✕ 只是隐藏到托盘，卡住的状态跟着原进程一起留着，
        /// 用户看到的就是"助手和微信冲突、关掉重开也不解决"。
        /// 连续两次判定（约 4 秒）才动手，避免通话窗口只是换了个新句柄（微信切换小窗/悬浮窗）就被误杀。
        /// </summary>
        private void OnCallWatchdogTick(object? sender, EventArgs e)
        {
            try
            {
                if (_recordingService == null || _watchdogCallHwnd == IntPtr.Zero)
                {
                    _callWatchdogTimer.Stop();
                    return;
                }

                // 看门狗目标"存在"不等于"通话还在"：只藏不销毁的通话窗口 IsWindow 一直为真，
                // 以前只看存在性时这个兜底永远不会触发（少录一段 远好于 停不下来，见 Recorder 同名取舍）。
                // 这里带句柄调用：比"这一通的窗口"更早被认可的窗口（全天可见的微信主窗口）不算数，
                // 否则结束事件真丢了的时候，看门狗也被它一直压住，录音同样停不下来。
                if (WindowMonitor.WindowIsVisible(_watchdogCallHwnd)
                    || _windowMonitorService?.AnyTrackedCallWindowAlive(_watchdogCallHwnd) == true)
                {
                    _watchdogStrikes = 0;
                    return;
                }

                // 注意：这里绝不能因为 !IsRecording() 就退场 —— 通话窗口出现后还有可配置的延迟启动，
                // 打开蓝牙免提端点也可能要 2~3 秒，这期间 IsRecording() 还是 false。
                // 以前按它退场，等于在蓝牙场景下看门狗永远提前关掉，结束事件一丢录音就再也停不下来。
                if (++_watchdogStrikes < _callWatchdogRequiredStrikes) return;

                _watchdogStrikes = 0;
                _watchdogCallHwnd = IntPtr.Zero;
                _callWatchdogTimer.Stop();
                _logms.LogWarning(
                    "通话窗口已经消失，但没有收到结束事件（监控重建或钩子丢事件），按通话结束收尾，避免麦克风一直被占用",
                    "系统");
                // 不管此刻是"已在录音"还是"延迟启动/正在打开设备"，都走同一个停止入口：
                // 它会取消待启动任务、给正在建立的会话打上停止标记，不会留下没人能停的录音。
                _recordingService.StopRecording();
            }
            catch (Exception ex)
            {
                // 看门狗本身出问题绝不能连累录音
                logger.Warn(ex, "通话窗口看门狗异常");
            }
        }

        private string GetProcessNameFromHwnd(IntPtr hwnd)
        {
            WindowMonitor.GetWindowThreadProcessId(hwnd, out uint processId);
            try
            {
                Process process = Process.GetProcessById((int)processId);
                return process.ProcessName;
            }
            catch
            {
                return "Unknown";
            }
        }

        private string GetWindowTitleFromHwnd(IntPtr hwnd)
        {
            return WindowInfo.GetWindowTitle(hwnd);
        }

        partial void OnSelectedFormatChanged(AudioFormat value)
        {
            // 把界面选项拨回服务的实际格式时，不要再走一遍"是否停止录音"的对话框
            if (_restoringFormat) return;

            if (_recordingService.IsRecording())
            {
                if (!_dialogs.Confirm("检测到正在录制,为更改音频格式需要停止录制,是否继续更换音频格式", "设置更改"))
                {
                    // 取消就是取消：界面选项要拨回当前录音正在用的格式，
                    // 也不能再往下写配置/服务 —— 旧写法会继续执行，等于"点了取消还是改了"。
                    _restoringFormat = true;
                    try
                    {
                        SelectedFormat = _recordingService.SelectedFormat;
                    }
                    finally
                    {
                        _restoringFormat = false;
                    }

                    _logms.LogMessage("用户已取消更改所选录制音频格式", "用户取消更改音频格式");
                    return;
                }

                _recordingService.StopRecording();
                _logms.LogMessage($"所选录制音频格式已更改为: {value}", "用户确认更改音频格式");
            }

            _recordingService.SelectedFormat = value;

            // 服务可能因为"收尾还没落地"拒绝修改：把界面拨回真实值，避免界面/配置/实际三边不一致
            if (_recordingService.SelectedFormat != value)
            {
                _restoringFormat = true;
                try
                {
                    SelectedFormat = _recordingService.SelectedFormat;
                }
                finally
                {
                    _restoringFormat = false;
                }

                return;
            }

            _logms.LogMessage($"所选录制音频格式已更改为: {value}", "设置更改");
        }

        public bool SetHotkey(HotkeyDefinition hotkey)
        {
            return _hotkeyService.SetHotkey(hotkey);
        }

        public bool SetStopHotkey(HotkeyDefinition hotkey)
        {
            return _hotkeyService.SetStopHotkey(hotkey);
        }

        public void ReinitializeWindowMonitor()
        {
            // 复用现有服务实例，把最新的监控窗口列表推进去；底层 hook 会被重建。
            if (_windowMonitorService == null)
            {
                InitializeWindowMonitorService();
                _logms?.LogMessage("监控配置已更新，已即时生效", "系统设置");
                return;
            }

            // 在 UI 线程先做快照，再把重建放到后台：
            // 旧实例 Dispose 内部要等事件工作线程退出（最长 1 秒），放在 UI 线程会冻结界面。
            List<MonitoredWindow> snapshot = _globalVm.MonitoredWindows.ToList();
            WindowMonitorService monitor = _windowMonitorService;
            _ = Task.Run(() =>
            {
                try
                {
                    monitor.UpdateMonitoredWindows(snapshot);
                    _logms?.LogMessage("监控配置已更新，已即时生效", "系统设置");
                }
                catch (Exception ex)
                {
                    _logms?.LogWarning($"重建窗口监听失败(旧监听仍在工作): {ex.Message}", "系统设置");
                }
            });
        }

        public void RequestMonitorRefresh()
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                _monitorRefreshTimer.Stop();
                _monitorRefreshTimer.Start();
            });
        }

        private void OnMonitorConfigChanged(object? sender, EventArgs e)
        {
            RequestMonitorRefresh();
        }

        private void OnMonitorRefreshTimerTick(object? sender, EventArgs e)
        {
            _monitorRefreshTimer.Stop();
            // 快照在 UI 线程完成，重建在 ReinitializeWindowMonitor 内部转后台
            ReinitializeWindowMonitor();
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                GlobalMVVM.MonitorConfigChanged -= OnMonitorConfigChanged;
                _monitorRefreshTimer.Stop();
                _callWatchdogTimer.Stop();
                _hotkeyService?.Dispose();
                _recordingService?.Dispose();
                _windowMonitorService?.Dispose();
                _trayIconManager?.Dispose();
            }

            _disposed = true;
        }

        ~MainViewModel()
        {
            Dispose(false);
        }
    }
}