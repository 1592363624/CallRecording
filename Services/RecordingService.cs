using System.IO;
using CallRecording.Models;
using MySharedProject.Model;
using NAudio.CoreAudioApi;
using static CallRecording.Models.Recorder;

namespace CallRecording.Services;

/// <summary>
/// 录音服务的对外接口与启动编排。
/// 这里决定"什么时候挂系统声音采集"：蓝牙免提切换会重建播放端点，
/// 所以先开麦克风，等切换完成后再按当时的默认播放设备挂载 loopback。
/// 采集本身仍在 UI(STA) 线程创建（IAudioClient 首次使用要求在 STA 线程），
/// 等待放在 Task.Delay 上，不阻塞界面。
/// </summary>
public class RecordingService : IDisposable
{
    /// <summary>不采集系统声音，只录麦克风</summary>
    public const string PolicyMicOnly = "仅麦克风";

    /// <summary>麦克风与系统声音同时启动（旧版行为，仅格式跟随设备）</summary>
    public const string PolicySimultaneous = "双路同时";

    /// <summary>默认：先麦克风，蓝牙场景等协议切换完成后再挂系统声音</summary>
    public const string PolicyAuto = "自动";

    private readonly Logms _logms;
    private Recorder _recorder;
    private string _recordingSavePath = "";
    private AudioFormat _selectedFormat;
    private bool _disposed = false;

    public event EventHandler RecordingStarted;
    public event EventHandler RecordingStopped;
    public event EventHandler RecordingPaused;
    public event EventHandler RecordingResumed;

    /// <summary>录音过程中的降级提示（例如已只录到本端声音），用于通知用户</summary>
    public event EventHandler<string>? RecordingDegraded;

    public RecordingService(Logms logms)
    {
        _logms = logms;
        // 顺序很重要：先读配置，再用读到的输出格式构造采集器
        LoadSettings();
        InitializeRecorder();
    }

    private void InitializeRecorder()
    {
        _recorder = new Recorder(_logms, _selectedFormat);
        _recorder.RecordingStopped += OnRecorderStopped;
    }

    private void LoadSettings()
    {
        _recordingSavePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings");
        if (!Directory.Exists(_recordingSavePath))
        {
            try
            {
                Directory.CreateDirectory(_recordingSavePath);
                ConfigurationHelper.SetSetting("OutputDirectory", _recordingSavePath);
            }
            catch
            {
                // 目录创建失败时回退到程序目录，不阻塞启动
            }
        }

        _recordingSavePath = ConfigurationHelper.GetSetting("OutputDirectory");
        string? root = Path.GetPathRoot(_recordingSavePath);
        if (string.IsNullOrEmpty(root))
        {
            ConfigurationHelper.SetSetting("OutputDirectory", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings"));
            _recordingSavePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings");
        }

        string formatStr = ConfigurationHelper.GetSetting("音频格式");
        _selectedFormat = formatStr == "MP3" ? AudioFormat.MP3 : AudioFormat.WAV;
    }

    public string RecordingSavePath
    {
        get => _recordingSavePath;
        set
        {
            if (_recordingSavePath != value)
            {
                _recordingSavePath = value;
                ConfigurationHelper.SetSetting("OutputDirectory", value);
            }
        }
    }

    public AudioFormat SelectedFormat
    {
        get => _selectedFormat;
        set
        {
            if (_selectedFormat != value)
            {
                if (IsRecording())
                {
                    throw new InvalidOperationException("Cannot change format while recording");
                }

                _selectedFormat = value;
                _recorder.UpdateAudioFormat(value);
                ConfigurationHelper.SetSetting("音频格式", value.ToString());
            }
        }
    }

    public bool IsKeepOriginalFiles
    {
        get
        {
            bool.TryParse(ConfigurationHelper.GetSetting("保留独立录音文件"), out bool result);
            return result;
        }
        set { ConfigurationHelper.SetSetting("保留独立录音文件", value.ToString()); }
    }

    /// <summary>当前是否已挂载系统声音采集</summary>
    public bool IsCapturingSystemSound => _recorder != null && _recorder.IsCapturingSystemSound;

    /// <summary>
    /// 启动录音（幂等：已在录音中直接返回 true）。
    /// 失败时不触发 RecordingStarted，并通过 errorMessage 返回原因。
    /// </summary>
    public bool StartRecording(string softwareName, out string errorMessage)
    {
        errorMessage = string.Empty;

        if (IsRecording())
        {
            _logms.LogMessage("当前已在录音中，忽略本次启动请求", "录音服务");
            return true;
        }

        _logms.LogMessage($"收到录音启动请求: 标识={softwareName}, 保存目录={_recordingSavePath}", "录音服务");

        if (!_recorder.StartMicrophone(_recordingSavePath, softwareName, out errorMessage))
        {
            _logms.LogError($"录音启动失败: {errorMessage}", "录音服务");
            return false;
        }

        RecordingStarted?.Invoke(this, EventArgs.Empty);
        ScheduleSystemSoundCapture();
        return true;
    }

    /// <summary>未录音时启动、录音中暂停/恢复</summary>
    public bool ToggleRecording(out string errorMessage)
    {
        errorMessage = string.Empty;

        if (IsRecording())
        {
            if (IsPaused()) ResumeRecording();
            else PauseRecording();
            return true;
        }

        return StartRecording("通话", out errorMessage);
    }

    /// <summary>
    /// 按策略决定系统声音采集的挂载时机。
    /// 蓝牙场景下"打开免提麦克风"会让系统把默认播放端点从 A2DP 立体声换成免提端点，
    /// 立刻挂载会抓到一个正在被拆掉的端点，因此等待协议切换完成后再重新解析默认播放设备。
    /// </summary>
    private void ScheduleSystemSoundCapture()
    {
        string policy = ReadPolicy();

        var render = AudioDeviceScanner.Describe(AudioDeviceScanner.OpenDefault(DataFlow.Render, Role.Multimedia));
        var capture = AudioDeviceScanner.Describe(AudioDeviceScanner.OpenDefault(DataFlow.Capture, Role.Console));
        bool isBluetoothScenario = AudioDeviceScanner.WillSwitchProfile(render, capture);

        int waitMs = GetIntSetting("蓝牙端点切换等待毫秒", 1200);
        if (policy == PolicySimultaneous) waitMs = 0;

        _logms.LogMessage(
            $"系统声音采集策略: 策略={policy}, 蓝牙免提切换场景={isBluetoothScenario}, " +
            $"播放端点={render.FriendlyName}({render.MixDescription}), 录制端点={capture.FriendlyName}({capture.MixDescription}), " +
            $"等待={waitMs}ms",
            "录音服务");

        if (policy == PolicyMicOnly || (isBluetoothScenario && policy == PolicyMicOnly))
        {
            _recorder.SkipSystemSoundCapture($"策略={PolicyMicOnly}");
            RecordingDegraded?.Invoke(this, "已按设置只录制麦克风(本端)声音，录音文件里不会有对方声音");
            return;
        }

        if (waitMs <= 0 || !isBluetoothScenario)
        {
            AttachNow();
            return;
        }

        // 等待协议切换：Task.Delay 不占线程，回调再回到 UI(STA) 线程创建采集器。
        // IAudioClient 首次使用要求在 STA 线程上，所以没有 Dispatcher 时也另开 STA 线程，
        // 绝不能在线程池(MTA)线程上创建采集器。
        _ = Task.Delay(waitMs).ContinueWith(_ =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                dispatcher.BeginInvoke(() =>
                {
                    if (_recorder.IsRecording()) AttachNow();
                });
                return;
            }

            var sta = new Thread(() =>
            {
                if (_recorder.IsRecording()) AttachNow();
            }) { IsBackground = true };
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
        }, TaskScheduler.Default);
    }

    private void AttachNow()
    {
        if (_recorder.AttachSystemSoundCapture(out string error)) return;

        // 只录到了本端声音时必须让用户知道，否则会误以为"软件坏了一半"
        if (!string.IsNullOrEmpty(error) && !_recorder.IsCapturingSystemSound && _recorder.IsRecording())
        {
            RecordingDegraded?.Invoke(this, error);
        }
    }

    public void StopRecording()
    {
        if (IsRecording())
        {
            _logms.LogMessage("收到录音停止请求", "录音服务");
            _recorder.StopRecording();
        }
    }

    public void PauseRecording()
    {
        if (IsRecording() && !IsPaused())
        {
            _recorder.PauseRecording();
            RecordingPaused?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ResumeRecording()
    {
        if (IsRecording() && IsPaused())
        {
            _recorder.ResumeRecording();
            RecordingResumed?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsRecording()
    {
        return _recorder != null && _recorder.IsRecording();
    }

    public bool IsPaused()
    {
        return _recorder != null && _recorder.IsPaused();
    }

    /// <summary>读策略；配置不可用绝不能影响录音启动，异常一律回落到"自动"</summary>
    private static string ReadPolicy()
    {
        try
        {
            string raw = ConfigurationHelper.GetSetting("蓝牙录音策略");
            if (string.IsNullOrWhiteSpace(raw) || raw == "NULL") return PolicyAuto;
            return raw.Trim();
        }
        catch
        {
            return PolicyAuto;
        }
    }

    private static int GetIntSetting(string key, int defaultValue)
    {
        try
        {
            string raw = ConfigurationHelper.GetSetting(key);
            return int.TryParse(raw, out int value) && value >= 0 ? value : defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    private void OnRecorderStopped(object? sender, EventArgs e)
    {
        RecordingStopped?.Invoke(this, EventArgs.Empty);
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
            if (_recorder != null)
            {
                _recorder.RecordingStopped -= OnRecorderStopped;
                if (_recorder.IsRecording())
                {
                    _recorder.StopRecording();
                }

                _recorder = null!;
            }
        }

        _disposed = true;
    }

    ~RecordingService()
    {
        Dispose(false);
    }
}
