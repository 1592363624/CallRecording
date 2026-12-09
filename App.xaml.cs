using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CallRecording.Models;
using CallRecording.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Configuration;
using MySharedProject;
using MySharedProject.Model;
using MySharedProject.Model.MyAuth;
using NLog;

namespace CallRecording;

[ObservableObject]
public partial class App : Application
{
    [ObservableProperty] private string directorySize = "获取失败";

    [ObservableProperty] private string diskUsage = "获取失败";

    // 在线状态颜色
    [ObservableProperty] private Brush onlineStatusColor = Brushes.Red;

    [ObservableProperty] private string onlineStatusToolTip = "离线";

    string? reftoken;
    public IConfiguration Configuration { get; private set; }
    private static readonly Logger logger = LogManager.GetCurrentClassLogger();

    // 在线状态灯用的画刷。心跳循环跑在工作线程上，而未冻结的 Freezable 有线程亲和性、
    // 跨线程读取会抛异常，所以三个画刷一律在启动时（UI 线程）从主题里取好并冻结，
    // 工作线程只读引用、不再碰资源字典。
    private static Brush _statusOnlineBrush = Brushes.Green;
    private static Brush _statusUpdateBrush = Brushes.Orange;
    private static Brush _statusOfflineBrush = Brushes.Red;

    /// <summary>
    /// 取主题里的状态色（Themes/Tokens.xaml）。取不到时退回原来的系统色，
    /// 保证主题字典缺失也不会让状态灯变成没颜色。
    /// </summary>
    private static void CacheStatusBrushes()
    {
        _statusOnlineBrush = FrozenFrom("StatusOnlineBrush", _statusOnlineBrush);
        _statusUpdateBrush = FrozenFrom("StatusUpdateBrush", _statusUpdateBrush);
        _statusOfflineBrush = FrozenFrom("StatusOfflineBrush", _statusOfflineBrush);
    }

    private static Brush FrozenFrom(string key, Brush fallback)
    {
        if (Current.TryFindResource(key) is not SolidColorBrush source) return fallback;
        if (source.IsFrozen) return source;

        var clone = source.Clone();
        clone.Freeze();
        return clone;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        logger.Info("程序启动");

        // 必须在任何窗口出现之前取资源：MainWindow 的 StartupUri 在这之后才会被解析
        CacheStatusBrushes();
        // 首帧心跳之前也显示成主题色，而不是遗留的 Brushes.Red
        OnlineStatusColor = _statusOfflineBrush;

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            File.AppendAllText("Exception.log", $"{DateTime.Now}\n{e.ExceptionObject}\n");
        };

        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            File.AppendAllText("Exception.log", $"{DateTime.Now}\n{e.Exception}\n");
            e.SetObserved();
        };


        //禁止重复运行
        if (Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Length > 1)
        {
            // 主窗口右上角 ✕ 只是藏进托盘，进程一直在跑；用户点 ✕ 再双击图标时，
            // 真正在录的还是那个老进程。提示必须说清楚怎么退，否则"重启软件"这个动作本身是无效的。
            NotificationService.ShowNotification(
                "通话录音助手已在运行",
                "右上角 ✕ 只是隐藏到托盘，录音的还是原来那个进程。要真正重启请先在托盘图标上右键「退出」；" +
                "本次启动已自动关闭。");
            Environment.Exit(0);
        }

        //释放appsettings.json配置文件
        Utils.EnsureAppSettingsFile();
        //初始化配置文件&补充新增配置项
        ConfigurationHelper.LoadConfiguration();
        Utils.InitAppsettings();

        //可以屏蔽这段正常运行 因为是用的共享项目的代码

        GetSysInfo();

        if (ConfigurationHelper.GetSetting("Is_Rge") != "YYY")
        {
            await loadConfiguration();
        }

        Login();

        //可以屏蔽这段正常运行 因为是用的共享项目的代码
    }


    private void GetSysInfo()
    {
        DataSource.ComputerUserName = Environment.UserName;
        DataSource.Device_info = ConfigurationHelper.GetSetting("Device_info");
        DataSource.Device_code = ConfigurationHelper.GetSetting("Device_code");
    }


    private async void Login()
    {
        try
        {
            string msg =
                MySharedProject.Model.MyAuth.Login.SoftLogin(ConfigurationHelper.GetSetting("User"), null, null,
                    ref reftoken);
            Debug.WriteLine(msg);

            if (msg == "登录成功")
            {
                //心跳
                await Task.Run(async () =>
                {
                    //Thread.Sleep(160000);
                    while (true)
                    {
                        string msg = Heart.SoftHeart(reftoken);
                        if (msg == "心跳成功" && !GlobalsVariables.是否有新版本)
                        {
                            OnlineStatusColor = _statusOnlineBrush;
                            OnlineStatusToolTip = "运行正常";
                        }
                        else if (GlobalsVariables.是否有新版本)
                        {
                            OnlineStatusColor = _statusUpdateBrush;
                            OnlineStatusToolTip = "有新版本";
                        }
                        else
                        {
                            OnlineStatusColor = _statusOfflineBrush;
                            OnlineStatusToolTip = "离线状态";
                        }

                        await Task.Delay(160000);
                    }
                });
            }
            else if (msg == "账号不存在")
            {
                await loadConfiguration();
                Login();
                //心跳
                await Task.Run(async () =>
                {
                    //Thread.Sleep(160000);
                    while (true)
                    {
                        string msg = Heart.SoftHeart(reftoken);
                        await Task.Delay(160000);
                    }
                });
            }
        }
        catch (Exception e)
        {
            // 
        }
    }


    public async Task loadConfiguration()
    {
        try
        {
            // 获取任务的结果
            Task<string> operatingSystemVersionTask = Task.Run(() => Api.GetOperatingSystemVersion());
            Task<string> machineCodeTask = Task.Run(() => Api.GetMachineCode());

            // 等待任务完成
            await Task.WhenAll(operatingSystemVersionTask, machineCodeTask);

            // 获取任务的结果
            string operatingSystemVersion = operatingSystemVersionTask.GetAwaiter().GetResult();
            string machineCode = machineCodeTask.GetAwaiter().GetResult();

            ConfigurationHelper.SetSetting("Device_info", operatingSystemVersion);
            ConfigurationHelper.SetSetting("Device_code", machineCode);
            ConfigurationHelper.SetSetting("ComputerUserName", DataSource.ComputerUserName);

            // 设置设备信息
            DataSource.Device_info = operatingSystemVersion;
            DataSource.Device_code = machineCode;
        }
        catch (Exception ex)
        {
            // 处理异常
            Debug.WriteLine(ex.Message);
        }

        string user = DataSource.ComputerUserName + Api.GetCurrentTimestamp();
        ConfigurationHelper.SetSetting("User", user);

        string msg = Register.SoftRegister(user);
        Debug.WriteLine(msg);

        if (msg == "注册成功")
        {
            ConfigurationHelper.SetSetting("Is_Rge", "YYY");
        }
    }
}