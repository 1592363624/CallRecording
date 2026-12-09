using System.IO;
using CallRecording.Models;
using MySharedProject.Model;
using NAudio.CoreAudioApi;
using static CallRecording.Models.Recorder;

namespace CallRecording.Services;

/// <summary>
/// 录音服务的对外接口与启动编排。
/// 这里决定三件事：
/// 1. 什么时候才去打开采集设备。蓝牙多点耳机在"手机通话结束切回电脑"的瞬间会把免提端点销毁重建，
///    而微信音视频通话窗口出现的同一时刻正是它自己初始化音频图的时候。
///    助手抢在同一毫秒去开麦克风，等于在别人的音频图刚搭起来时把端点重开一遍——
///    用户反馈的"助手和微信冲突、通话双端无声、重连蓝牙也救不回来"就是这么来的。
///    所以窗口事件先延迟一小段（可配置），让微信先把设备开好，我们再挂上去。
/// 2. 什么时候挂系统声音(loopback)采集：蓝牙免提切换会重建播放端点，
///    所以先开麦克风，等切换完成后再按当时的默认播放设备挂载。
/// 3. 端点被系统拆掉时怎么续：全程监听 IMMNotificationClient 事件，
///    录音中收到默认设备变更就转给 <see cref="Recorder"/> 重挂音轨。
/// 等端点、开 IAudioClient、建临时文件这些都不在界面线程上做：通话窗口事件与快捷键只负责把请求
/// 丢进 RunDeviceWork（实测在界面线程上开一次设备要 2~3 秒，卡住的正是整个窗口和停止快捷键）。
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
    private readonly AppState _appState;
    private Recorder _recorder = null!;
    private string _recordingSavePath = "";
    private AudioFormat _selectedFormat;
    private bool _disposed = false;

    /// <summary>音频端点变化监听（进程级常驻，录音内外都记，用于还原"到底是哪一步把端点拆了"）</summary>
    private AudioEndpointWatcher? _watcher;

    /// <summary>窗口触发但还在延迟中的启动任务</summary>
    private CancellationTokenSource? _pendingStart;

    /// <summary>本次会话是否已经受理过停止请求（HIDE + DESTROY 会连着来两次）</summary>
    /// <summary>把"判断是否已在录音 + 开会话 + 发通知"锁成一个整体动作，避免并发启动请求重复通知</summary>
    private readonly object _startGate = new();

    /// <summary>已经收到过停止请求：停止之后到真正收尾完成之间，不能再被当成"还在录音"重复停止</summary>
    private volatile bool _stopRequested;

    public event EventHandler? RecordingStarted;
    public event EventHandler? RecordingStopped;
    public event EventHandler? RecordingPaused;
    public event EventHandler? RecordingResumed;

    /// <summary>录音过程中的降级提示（例如已只录到本端声音），用于通知用户</summary>
    public event EventHandler<string>? RecordingDegraded;

    /// <summary>延迟启动最终失败时的原因（界面据此弹通知；同步启动路径仍用 out 参数）</summary>
    public event EventHandler<string>? RecordingStartFailed;

    /// <summary>
    /// 挂断后有一路采集端点没立刻放开：录音已经落盘，但蓝牙耳机可能暂时回不到高音质通道。
    /// 界面单独提示一条，别让它看起来像"助手把耳机卡死了"。
    /// </summary>
    public event EventHandler<string>? EndpointHeldHint;

    /// <summary>同一次收尾里几路都超时也只说一次，别连着弹三四条通知</summary>
    private long _lastEndpointHeldHintAtTicks;

    public RecordingService(Logms logms, AppState appState)
    {
        _logms = logms;
        _appState = appState;
        // 顺序很重要：先读配置，再用读到的输出格式构造采集器
        LoadSettings();
        InitializeRecorder();
        StartEndpointWatch();
        CleanupStaleTempFiles();
    }

    /// <summary>
    /// 启动时清理崩溃/强杀留下的临时音轨。
    /// 正常收尾会删掉 .tmp 里的文件；进程被强杀时来不及删，长期运行会越积越多。
    /// 只删超过配置「临时文件保留天数」的文件，给排查现场留出时间。
    /// </summary>
    private void CleanupStaleTempFiles()
    {
        int days = GetIntSetting("临时文件保留天数", 3);
        if (days <= 0) return;

        string savePath = _recordingSavePath;
        _ = Task.Run(() =>
        {
            int deleted = 0;
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-days);
                string tempRoot = System.IO.Path.Combine(savePath, ".tmp");

                if (System.IO.Directory.Exists(tempRoot))
                {
                    foreach (string file in System.IO.Directory.EnumerateFiles(
                                 tempRoot, "*.tmp.wav", System.IO.SearchOption.AllDirectories))
                    {
                        try
                        {
                            if (System.IO.File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                            System.IO.File.Delete(file);
                            deleted++;
                        }
                        catch
                        {
                            // 单个文件删不掉不影响其他清理
                        }
                    }
                }

                // 兼容旧版本：临时轨曾经直接落在输出根目录
                if (System.IO.Directory.Exists(savePath))
                {
                    foreach (string file in System.IO.Directory.EnumerateFiles(
                                 savePath, "*.tmp.wav", System.IO.SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            if (System.IO.File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                            System.IO.File.Delete(file);
                            deleted++;
                        }
                        catch
                        {
                        }
                    }
                }

                if (deleted > 0)
                {
                    _logms.LogDetail($"启动清理: 已删除 {deleted} 个超过 {days} 天的残留临时音轨", "录音服务");
                }
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"清理残留临时音轨失败(不影响录音): {ex.Message}", "录音服务");
            }
        });
    }

    private void InitializeRecorder()
    {
        _recorder = new Recorder(_logms, _selectedFormat, _appState, RunDeviceWork);
        _recorder.RecordingStopped += OnRecorderStopped;
        // 采到 0 字节走同一条用户可见通道：现场最怕的不是录坏，而是"说在录其实什么都没录到"
        _recorder.NoAudioDataDetected += OnNoAudioData;
        _recorder.EndpointMayBeHeld += OnEndpointMayBeHeld;
    }

    /// <summary>0 字节自检的出口：和别的降级共用一条通知通道</summary>
    private void OnNoAudioData(object? sender, string message)
    {
        RecordingDegraded?.Invoke(this, message);
    }

    /// <summary>
    /// 端点没在预算内放开的出口。这一条不是录音失败（成品已经落盘），说的是"耳机什么时候回到电脑"，
    /// 所以走单独的通知通道、并且一次收尾只说一次：连着弹三四条只会让用户以为程序出大问题了。
    /// </summary>
    private void OnEndpointMayBeHeld(object? sender, string message)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastEndpointHeldHintAtTicks);
        int cooldownMs = GetIntSetting("端点占用提示冷却毫秒", 30000);
        if (cooldownMs > 0 && now - last < cooldownMs && last != 0) return;
        Interlocked.Exchange(ref _lastEndpointHeldHintAtTicks, now);

        EndpointHeldHint?.Invoke(this, message);
    }

    /// <summary>
    /// 设备相关工作一律丢到线程池，绝不占界面线程，也绝不占 WASAPI 通知回调线程。
    /// 两条实测（2026-10-15，本机真端点）：
    /// - MTA 线程池线程上创建/启动/收数据完全正常（麦克风与 loopback 都满速，0.9 秒各 330240 字节），
    ///   旧注释"绝不能在线程池(MTA)线程上建采集器"不成立；
    /// - 把这些活儿投到界面线程，一次麦克风重连就把界面卡住 210ms（空闲 ping 6ms），
    ///   而现场端点正在重建时同一段最长要占 DeviceWaitMs(默认 2500ms)。
    /// 界面相关的东西不依赖这里：Logms 自己会投 Dispatcher，通知走 Toast，事件处理方各自 InvokeAsync。
    /// </summary>
    private void RunDeviceWork(Action action)
    {
        _ = Task.Run(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"后台设备工作任务异常: {ex.Message}", "录音服务");
            }
        });
    }

    /// <summary>
    /// 端点监听在启动瞬间可能因为音频服务还没就绪而注册失败（见 StartEndpointWatch）。
    /// 每次开录前再试一次；成功/失败都只影响自动恢复能力，绝不阻断录音本身。
    /// </summary>
    private void TryEnsureEndpointWatch()
    {
        var watcher = _watcher;
        if (watcher == null) return;

        try
        {
            if (watcher.IsRegistered) return;
            if (watcher.EnsureRegistered())
                _logms.LogWarning("音频端点变化监听已补注册成功，本次录音可自动识别设备重建", "录音服务");
        }
        catch (Exception ex)
        {
            _logms.LogWarning($"音频端点变化监听补注册失败(不影响基本录音): {ex.Message}", "录音服务");
        }
    }

    private void StartEndpointWatch()
    {
        try
        {
            _watcher = new AudioEndpointWatcher
            {
                LogPropertyChanges = false
            };
            _watcher.Changed += OnEndpointChanged;

            if (!_watcher.IsRegistered)
                _logms.LogWarning("音频端点变化监听注册失败，录音中遇到设备重建将无法自动识别", "录音服务");
        }
        catch (Exception ex)
        {
            // 监听只是诊断+恢复的辅助，起不来绝不能让录音不可用
            _watcher = null;
            _logms.LogWarning($"音频端点变化监听启动失败(不影响基本录音): {ex.Message}", "录音服务");
        }
    }

    /// <summary>端点事件转交给录音器的次数（自检与现场诊断用：能区分"系统没发事件"和"发了但没重连"）</summary>
    public int EndpointChangeForwarded => System.Threading.Interlocked.CompareExchange(ref _endpointChangeForwarded, 0, 0);
    private int _endpointChangeForwarded;

    /// <summary>回调来自 COM 工作线程：记日志可以直接写，动采集对象交给后台设备工作线程</summary>
    private void OnEndpointChanged(AudioEndpointChange change)
    {
        // 这里原来第一行是 if (!GetBoolSetting("记录音频设备变化日志", true)) return;
        // ——一个纯诊断开关把整条"端点重建后自动重连"也一起关掉了：用户只想少写点日志，
        // 结果蓝牙回切后系统声音/麦克风不再自动补挂，而且日志里一个字都没有，最难查。
        // 判据按各自语义分开：日志开关只管这行日志，重连开关只管要不要重连。
        if (GetBoolSetting("记录音频设备变化日志", true)
            && change.Kind != EndpointChangeKind.PropertyValueChanged)
        {
            // 属性变更事件在拖音量条时是密集的，只留最关键的几类
            _logms.LogDetail($"音频设备事件: {change}", "录音服务");
        }

        if (_recorder == null || !_recorder.IsRecording()) return;
        if (!GetBoolSetting("端点重建后自动重连", true)) return;

        try
        {
            System.Threading.Interlocked.Increment(ref _endpointChangeForwarded);
            RunDeviceWork(() => _recorder?.HandleEndpointChange(change));
        }
        catch (Exception ex)
        {
            _logms.LogWarning($"处理音频设备事件失败: {ex.Message}", "录音服务");
        }
    }

    private void LoadSettings()
    {
        // 顺序很要紧：先看用户配的 OutputDirectory，再决定要不要给一个默认值。
        // 旧写法是先判断「<exe>\Recordings 存不存在」，不存在就建出来并直接把配置键改掉，
        // 这一步发生在读取配置之前 —— 于是每换一个文件夹运行（从 GitHub Release 装新版最典型），
        // 用户原来选的保存目录就被无声地换掉了，录音没丢但出现在另一个文件夹里，
        // 看起来就跟"又录不上"一模一样。现在只有配置值确实不能用时才回落，并且一定留一行日志。
        string exeDefault = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings");
        string configured = ConfigurationHelper.GetSetting("OutputDirectory");
        string formatStr = ConfigurationHelper.GetSetting("音频格式");
        _selectedFormat = formatStr == "MP3" ? AudioFormat.MP3 : AudioFormat.WAV;

        bool usable = IsUsableDirectory(configured, out string problem);
        if (usable)
        {
            _recordingSavePath = configured;
            return;
        }

        bool hadConfigured = !string.IsNullOrWhiteSpace(configured) && configured != "NULL";
        bool wasAbsolute = hadConfigured && IsAbsolutePath(configured);

        if (hadConfigured)
        {
            // 绝对路径（U 盘/移动硬盘/网络盘暂时离线、权限问题）只回退本次运行，绝不覆盖配置：
            // 用户把设备插回来后，录音必须还能回到原目录。只有空值/相对路径这种从未有效过的配置才写回默认值。
            _logms.LogWarning(
                wasAbsolute
                    ? $"保存目录暂时不可用（{problem}），本次改存程序目录：{exeDefault}；配置仍保留「{configured}」，设备恢复后重新启动软件即可继续使用原目录"
                    : $"保存目录配置不可用（{problem}），改用程序目录：{exeDefault}",
                "系统设置");
        }

        try
        {
            Directory.CreateDirectory(exeDefault);
            _recordingSavePath = exeDefault;
            if (!wasAbsolute) ConfigurationHelper.SetSetting("OutputDirectory", exeDefault);
        }
        catch (Exception ex)
        {
            // 连程序目录都建不出来（只读介质、权限）也要给一个非空路径，让后面创建目录那步去报明确的错
            _logms.LogError($"创建默认保存目录失败: {ex.Message}", "系统设置");
            _recordingSavePath = exeDefault;
        }
    }

    /// <summary>是否是带根（盘符/UNC）的绝对路径；相对路径无法保证落到用户预期位置</summary>
    private static bool IsAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return !string.IsNullOrEmpty(Path.GetPathRoot(path)) && Path.IsPathRooted(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>配置的保存目录能不能用：必须是绝对路径，且已存在或能创建出来</summary>
    private static bool IsUsableDirectory(string? path, out string problem)
    {
        problem = "";
        if (string.IsNullOrWhiteSpace(path) || path == "NULL")
        {
            problem = "没有配置值";
            return false;
        }

        try
        {
            if (!IsAbsolutePath(path))
            {
                problem = "不是绝对路径: " + path;
                return false;
            }

            if (Directory.Exists(path)) return true;
            Directory.CreateDirectory(path);
            return true;
        }
        catch (Exception ex)
        {
            problem = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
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
                // 这里原来直接 throw InvalidOperationException，而唯一的调用方是 WPF 的属性变更回调
                // （MainViewModel.OnSelectedFormatChanged，界面线程）。用户看着对话框点"取消"想不改了，
                // 收到的却是未处理异常——程序崩一下，或者格式根本没改成而没有任何提示。
                // 判据也要用 IsSessionLive()：用户点"确定"那条路会先 StopRecording，
                // 那之后到采集器落地之前 _isRecording 还是 true，按老写法这一步会照样抛出来。
                if (IsSessionLive())
                {
                    _logms.LogWarning("正在录音中，音频格式没有改动；请先停止录音再更换格式", "录音服务");
                    return;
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
    /// 通话窗口出现时走这里：先等一会儿再开采集设备。
    /// 延迟期间通话窗口被销毁的话，<see cref="CancelPendingStart"/> 会把这次启动取消掉。
    /// </summary>
    public void StartRecordingFromCallWindow(string softwareName)
    {
        int delayMs = GetIntSetting("通话窗口出现后延迟毫秒", 1200);

        // 上一通刚挂断还在收尾时，IsRecording() 仍然是 true，但那不是"这一通已经在录"：
        // ① 这里必须照旧等完蓝牙宽限期（协议还在切，立刻开麦克风就是和微信抢同一个免提端点，
        //    抢输了就是"录音没启动 + 通话双端无声"），
        // ② 延迟到点时也不能因为"看起来在录"直接放弃 —— 通话窗口的 CREATE 事件一辈子只来一次，
        //    放弃这一次就等于这一通电话整通不录（实测 Recorder 层同形状的坑：连打两通有 3/12 通没文件）。
        bool alreadyRecording = IsSessionLive();
        if (alreadyRecording || delayMs <= 0)
        {
            StartAndReport(softwareName);
            return;
        }

        CancelPendingStart("已有新的通话窗口事件");

        var cts = new CancellationTokenSource();
        _pendingStart = cts;
        _logms.LogDetail(
            $"通话窗口出现，{delayMs}ms 后再打开采集设备（避开与通话软件同时初始化音频端点）", "录音服务");

        _ = Task.Delay(delayMs, cts.Token).ContinueWith(t =>
        {
            try
            {
                if (t.IsCanceled || cts.IsCancellationRequested) return;
                if (_pendingStart != cts) return;
                _pendingStart = null;

                // 同样的判据：只有"真的还在录"才不必再开一次；上一通收尾中的那一会儿不算。
                if (IsSessionLive()) return;
                StartAndReport(softwareName);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"延迟启动回调异常: {ex.Message}", "录音服务");
            }
        }, TaskScheduler.Default);
    }

    /// <summary>延迟启动的最终结果：失败要让用户看见，不能只是"没录上"</summary>
    private void StartAndReport(string softwareName)
    {
        RunDeviceWork(() =>
        {
            if (!StartRecording(softwareName, out string error))
                RecordingStartFailed?.Invoke(this, error);
        });
    }

    /// <summary>通话结束（或窗口提前销毁）时取消还没真正开始的启动任务</summary>
    public void CancelPendingStart(string reason)
    {
        var cts = _pendingStart;
        if (cts == null) return;

        _pendingStart = null;
        try
        {
            cts.Cancel();
        }
        catch
        {
            // 故意不 Dispose：延迟任务里还引用着这个 token，提前释放会让回调读到已释放对象
        }

        _logms.LogDetail($"已取消等待中的录音启动: {reason}", "录音服务");
    }

    /// <summary>
    /// 启动录音（幂等：已在录音中直接返回 true）。
    /// 失败时不触发 RecordingStarted，并通过 errorMessage 返回原因。
    /// </summary>
    public bool StartRecording(string softwareName, out string errorMessage)
    {
        errorMessage = string.Empty;

        // 启动瞬间可能音频服务还没就绪，端点监听注册失败；每通开录前补一次，
        // 避免本次运行内蓝牙回切一直收不到事件、无法自动恢复。
        TryEnsureEndpointWatch();

        // 快捷键、通话窗口事件、延迟启动可能同时到达。"看有没有会话"和"开一个会话"
        // 必须是一个整体动作，否则两个请求都会以为是自己开起来的：
        // 结果是重复的 Started（重复闪烁、重复通知）和重复挂载系统声音。
        lock (_startGate)
        {
        if (IsSessionLive())
        {
            _logms.LogMessage("当前已在录音中，忽略本次启动请求", "录音服务");
            return true;
        }

        if (_recorder.IsStoppingPreviousSession)
            _logms.LogDetail("上一通已挂断但收尾还没落地，本次不把它当成\"正在录音\"，继续为这一通开录", "录音服务");

        _logms.LogMessage($"收到录音启动请求: 标识={softwareName}, 保存目录={_recordingSavePath}", "录音服务");

        // 会话编号只 in "真正 BeginSession" 时递增：并发来了第二个启动请求时，
        // StartMicrophone 也会返回 true（"我已经在录了"），照返回值发通知就是重复通知。
        int sessionBefore = _recorder.SessionCount;
        bool IsMine() => _recorder.SessionCount != sessionBefore;

        if (!_recorder.StartMicrophone(_recordingSavePath, softwareName, out errorMessage))
        {
            // 设备还没就绪这通电话就结束了：不是故障，别弹"录音启动失败"，
            // 也不要降级去只录对方声音（那会给一通已经不存在的电话挂上采集器）。
            // 这里返回 true 但没有新会话，调用方靠 SessionCount 判断归属，不会发出 Started 通知。
            if (Recorder.IsEndedBeforeStart(errorMessage))
            {
                _logms.LogDetail("通话在采集设备就绪之前已经结束，本次不启动录音，也不降级为只录对方声音", "录音服务");
                errorMessage = string.Empty;
                return true;
            }

            // 麦克风端点拿不到（蓝牙多点回切最常见）不等于这通电话录不了：
            // 先把对方声音录上，端点回来后由 Recorder 自己补上本端声音。
            string problem = AudioDeviceScanner.DescribeCaptureDefaultProblem();
            if (!string.IsNullOrEmpty(problem))
                _logms.LogError($"录音启动失败根因: {problem}", "录音服务");

            // 把"此刻系统里到底有哪些可用录音设备"一起留下：只有失败原因的话，
            // 分不清"耳机还没回到电脑"和"耳机回来了但默认指针没跟上"这两种处置完全不同的情况。
            // 但这两行要逐台读系统里所有端点（本机 51 台实测 3 秒），绝不能留在这条路上：
            // 这里是"麦克风拿不到，先只录对方声音"的分支，同步跑就等于把唯一还能录的那一路再推迟 3 秒，
            // 而且正好在耳机协议切换那一刻对音频栈重复施压（3.9.24 的 fuzz 回归 orphan=5 就是这么来的）。
            // 改成派到后台、并且和 Recorder 里的全量设备表共用同一把单飞闸。
            ScheduleFailureForensics();
            // 第三问：这两个默认端点上此刻已经有谁在放/在录（会话与归属进程）。
            // "端点没回来"和"端点回来了但被通话软件占着"要看的东西不一样，靠这一行分开。
            // 只读两个默认端点，毫秒级，可以留在原地——它是这条路上最有用的一行证据。
            _logms.LogError($"端点上的音频会话: 播放={AudioDeviceScanner.EndpointSessions(DataFlow.Render)}" +
                $" 录制={AudioDeviceScanner.EndpointSessions(DataFlow.Capture)}", "录音服务");

            // 「仅麦克风」是用户明确关掉对方声音的隐私选项：麦克风拿不到时绝不能再"降级去录系统声音"，
            // 否则等于用户设置了不录对方、程序还是录了。
            if (ReadPolicy() == PolicyMicOnly)
            {
                string policyError = $"麦克风当前不可用（{errorMessage}），且设置为「{PolicyMicOnly}」，本次不启动录音";
                _logms.LogError(policyError, "录音服务");
                if (_recorder.IsRecording()) _recorder.StopRecording();
                errorMessage = policyError;
                return false;
            }

            string loopbackError;
            if (!_recorder.StartLoopbackOnly(_recordingSavePath, softwareName, out loopbackError)
                || !_recorder.AttachSystemSoundCapture(out _))
            {
                if (_recorder.IsRecording()) _recorder.StopRecording();

                // 打开设备期间这通电话已结束：和麦克风分支一样按"通话结束"静默处理，
                // 不能给用户弹一条"录音启动失败"（那通电话已经不存在了）。
                if (Recorder.IsEndedBeforeStart(loopbackError))
                {
                    _logms.LogDetail("通话在降级录音就绪之前已经结束，本次不生成录音文件", "录音服务");
                    errorMessage = string.Empty;
                    return true;
                }

                _logms.LogError($"录音启动失败: {errorMessage}", "录音服务");
                return false;
            }

            if (!IsMine())
            {
                _logms.LogDetail("另一个启动请求已经先开始了本次会话，本次不再重复通知", "录音服务");
                return true;
            }

            _stopRequested = false;
            _logms.LogMessage("录音服务已启动(降级: 暂无本端麦克风)", "录音服务");
            RecordingStarted?.Invoke(this, EventArgs.Empty);
            RecordingDegraded?.Invoke(this,
                $"麦克风当前不可用（{errorMessage}），本次先只录制对方声音。" +
                (string.IsNullOrEmpty(problem)
                    ? "录制端点恢复后会自动补上。"
                    : $"{problem}——这种状态重开软件、重连蓝牙都改不动，需要在声音设置里重新选一次默认麦克风（或重启电脑）。"));
            return true;
        }

        if (!IsMine())
        {
            // 并发来了第二个请求（快捷键 + 通话窗口事件同时到）：会话已经在了，
            // 这里再发一次 Started 就是重复的通知和重复的闪烁，也不能再挂一遍系统声音
            _logms.LogDetail("另一个启动请求已经先开始了本次会话，本次不再重复通知", "录音服务");
            return true;
        }

        _stopRequested = false;
        RecordingStarted?.Invoke(this, EventArgs.Empty);
        ScheduleSystemSoundCapture();
        return true;
        }
    }

    /// <summary>未录音时启动、录音中暂停/恢复</summary>
    /// <summary>
    /// 真正还在录的那一段（不含"已请求停止、收尾还没落地"）。所有"要不要为这一通开录"的判断都用它：
    /// 直接用 IsRecording() 会把上一通的收尾期当成"这一通已经在录"，于是整通不录。
    /// </summary>
    private bool IsSessionLive()
    {
        return IsRecording() && _recorder != null && !_recorder.IsStoppingPreviousSession;
    }

    public bool ToggleRecording(out string errorMessage)
    {
        errorMessage = string.Empty;

        // 判据必须是 IsSessionLive()：上一通刚挂、采集器还在放开的路上时 _isRecording 仍然是 true，
        // 按老写法这时按快捷键会走"暂停/恢复"那一支——把一通正在咽气的录音"暂停"了，
        // 而这一通新电话一个字都没录。
        if (IsSessionLive())
        {
            if (IsPaused()) ResumeRecording();
            else PauseRecording();
            return true;
        }

        // 手动"开始录音"这一支要打开采集设备（实测 2~3 秒，前面还要加上一段"等上一通放开设备"），
        // 而这个入口是热键回调，正跑在界面线程上（MainViewModel.OnHotkeyPressed → Dispatcher.InvokeAsync）。
        // 留在这里就等于：用户按下快捷键后窗口卡死好几秒，期间停止快捷键、托盘闪烁、看门狗全部排队，
        // 看起来跟"录音把程序卡住了"一模一样。改成和通话窗口那条路同一套：设备工作挪到后台，
        // 真失败了由 RecordingStartFailed 事件提示（那个订阅已经把同样的文案发成通知）。
        RunDeviceWork(() =>
        {
            if (!StartRecording("通话", out string error))
                RecordingStartFailed?.Invoke(this, error);
        });
        return true;
    }

    /// <summary>
    /// 按策略决定系统声音采集的挂载时机。
    /// 蓝牙场景下"打开免提麦克风"会让系统把默认播放端点从 A2DP 立体声换成免提端点，
    /// 立刻挂载会抓到一个正在被拆掉的端点，因此等待协议切换完成后再重新解析默认播放设备。
    /// </summary>
    private void ScheduleSystemSoundCapture()
    {
        string policy = ReadPolicy();

        var render = DescribeDefaultEndpoint(DataFlow.Render, Role.Multimedia);
        var capture = DescribeDefaultEndpoint(DataFlow.Capture, Role.Console);
        if (capture.Id.Length == 0)
        {
            // 默认角色指针失效、通信角色已回到耳机时，仍要能识别出"蓝牙免提切换场景"，
            // 否则会立刻挂 loopback，正好抓在 A2DP 端点被拆掉的时刻（那次 0x80070490 的现场）。
            capture = DescribeDefaultEndpoint(DataFlow.Capture, Role.Communications);
        }

        bool isBluetoothScenario = AudioDeviceScanner.WillSwitchProfile(render, capture);

        int waitMs = GetIntSetting("蓝牙端点切换等待毫秒", 1200);
        if (policy == PolicySimultaneous) waitMs = 0;

        _logms.LogDetail(
            $"系统声音采集策略: 策略={policy}, 蓝牙免提切换场景={isBluetoothScenario}, " +
            $"播放端点={render.FriendlyName}({render.MixDescription}), 录制端点={capture.FriendlyName}({capture.MixDescription}), " +
            $"等待={waitMs}ms",
            "录音服务");

        if (policy == PolicyMicOnly)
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
        int armedSession = _recorder.SessionCount;
        _ = Task.Delay(waitMs).ContinueWith(_ =>
        {
            RunDeviceWork(() =>
            {
                // 必须还是排班时那次会话：新会话的 _isRecording 同样是 true，
                // 不绑会话的话，上一通电话排的这个延迟会把系统声音"提前"挂到下一通电话上，
                // 正好绕过这里故意等蓝牙协议切换的保护。
                if (_recorder.SessionCount != armedSession)
                {
                    _logms.LogDetail("上一次会话排的系统声音挂载已过期，本次不再执行", "录音服务");
                    return;
                }

                if (_recorder.IsRecording()) AttachNow();
            });
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 读取某个角色的默认端点快照；读不到时返回空快照。
    /// 这里必须读完立刻释放 MMDevice：旧写法把 OpenDefault 的返回值直接丢给 Describe，
    /// 每次判断都漏一个 COM 端点引用，长时间运行会越积越多。
    /// </summary>
    private static AudioEndpointInfo DescribeDefaultEndpoint(DataFlow flow, Role role)
    {
        using var device = AudioDeviceScanner.OpenDefault(flow, role);
        return AudioDeviceScanner.Describe(device);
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
        CancelPendingStart("收到停止请求");
        if (_recorder == null) return;

        // 这里原来开头就是 if (!IsRecording() || _stopRequested) return; —— 而 _isRecording 要等采集设备
        // 开好（实测 2~3 秒，端点被占用时更久）才在 BeginSession 里置真。挂断正好落在这段
        // "正在开设备"的窗口里时，停止请求被这个判断吃掉，Recorder 根本不知道有人挂了电话：
        // 它随后 BeginSession 成功，于是留下一通"再也没人来停"的录音 —— 麦克风一直被本进程占着，
        // 而 ✕ 只是隐藏到托盘，这个状态跟着原进程活到真正退出（用户说的"关掉重开也不解决"里就有这一种）。
        // Recorder.StopRecording 对"还没有会话"是安全的（它只看 _finalized/_stoppingByUser），
        // 所以只要"在录"或"正在建立会话"就必须转进去。
        bool stopping = _recorder.IsStoppingPreviousSession;
        if (!(_recorder.IsRecording() || _recorder.IsBeginningSession || stopping)) return;

        // 同一个通话窗口的 HIDE + DESTROY 会连着来两个事件：请求已经转过了就不再重复写日志
        if (!_stopRequested)
        {
            _stopRequested = true;
            _logms.LogMessage(_recorder.IsRecording()
                ? "收到录音停止请求"
                : "收到录音停止请求（采集设备还没开好，照样把这通标记为已结束，不让它变成没人能停的录音）", "录音服务");
        }

        _recorder.StopRecording();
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

    /// <summary>重取证两次之间至少要隔这么久：现场要的是一份"当时那一屏"，不是每通刷一份 3 秒的枚举</summary>
    private const int FailureForensicsMinIntervalMs = 30000;

    private static int _failureForensicsStarted;
    private static int _failureForensicsSkipped;
    private static long _failureForensicsLastTicks;

    /// <summary>给自动化用例读的两个计数：证明"派到后台 + 单飞 + 限流"真的生效，而不是照样每通跑 3 秒</summary>
    public static int FailureForensicsStarted => Volatile.Read(ref _failureForensicsStarted);

    public static int FailureForensicsSkipped => Volatile.Read(ref _failureForensicsSkipped);

    /// <summary>
    /// 麦克风没开成时要的那两行设备清单：逐台读系统里所有录音端点，本机实测约 3 秒。
    /// 这个方法自己必须立刻返回 —— 调用它的时刻正是"要把对方声音先录上"的时刻，
    /// 同步等 3 秒等于白白丢掉这通电话开头 3 秒的声音，还顺手在协议切换那一瞬间给音频栈加压
    /// （3.9.24 的 fuzz 因此留下 5 轮没放开的采集器）。
    /// 单飞闸和 Recorder 的全量设备表共用一把：分两把等于没有闸。
    /// </summary>
    private void ScheduleFailureForensics()
    {
        if (!Recorder.TryClaimDeviceForensics())
        {
            Interlocked.Increment(ref _failureForensicsSkipped);
            _logms.LogWarning("录音设备清单取证跳过（此刻已有一份全量端点枚举在跑）", "录音服务");
            return;
        }

        long now = Environment.TickCount64;
        int minIntervalMs = Math.Max(1000, GetIntSetting("设备取证最小间隔毫秒", FailureForensicsMinIntervalMs));
        if (now - Interlocked.Read(ref _failureForensicsLastTicks) < minIntervalMs)
        {
            Interlocked.Increment(ref _failureForensicsSkipped);
            Recorder.ReleaseDeviceForensics();
            _logms.LogWarning($"录音设备清单取证跳过（{minIntervalMs / 1000} 秒内已经取过一份）", "录音服务");
            return;
        }

        Interlocked.Exchange(ref _failureForensicsLastTicks, now);
        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Increment(ref _failureForensicsStarted);
                _logms.LogError($"当前活动录音设备清单: {AudioDeviceScanner.ActiveInventory(DataFlow.Capture)}", "录音服务");
                _logms.LogError($"未激活的蓝牙录音端点: {AudioDeviceScanner.InactiveBluetoothInventory(DataFlow.Capture)}", "录音服务");
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"录音设备清单取证失败(不影响录音): {ex.Message}", "录音服务");
            }
            finally
            {
                Recorder.ReleaseDeviceForensics();
            }
        });
    }

    private static int GetIntSetting(string key, int defaultValue)
    {
        return SettingsReader.GetInt(key, defaultValue);
    }

    private static bool GetBoolSetting(string key, bool defaultValue)
    {
        return SettingsReader.GetBool(key, defaultValue);
    }

    private void OnRecorderStopped(object? sender, EventArgs e)
    {
        RecordingStopped?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 程序退出前调用：取消待启动任务、停止当前录音，并等待收尾（混音/转码）完成。
    /// 返回 false 表示在超时时间内没等到，调用方应提示用户后再决定是否强制退出。
    /// </summary>
    public async Task<bool> ShutdownAsync(TimeSpan timeout)
    {
        CancelPendingStart("程序退出");

        Recorder? recorder = _recorder;
        if (recorder == null) return true;

        if (recorder.IsRecording() || recorder.IsBeginningSession || recorder.IsStoppingPreviousSession)
        {
            recorder.StopRecording();
        }

        return await recorder.WaitForFinalizeAsync(timeout).ConfigureAwait(false);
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
            CancelPendingStart("服务释放");

            if (_watcher != null)
            {
                _watcher.Changed -= OnEndpointChanged;
                _watcher.Dispose();
                _watcher = null;
            }

            if (_recorder != null)
            {
                _recorder.RecordingStopped -= OnRecorderStopped;
                _recorder.NoAudioDataDetected -= OnNoAudioData;
                _recorder.EndpointMayBeHeld -= OnEndpointMayBeHeld;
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
