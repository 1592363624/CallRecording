using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CallRecording.Services;
using MySharedProject.Model;
using NAudio.CoreAudioApi;
using NAudio.Lame;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CallRecording.Models
{
    /// <summary>
    /// 录音核心类：采集（麦克风 + 系统声音 loopback）→ 多轨临时 WAV → 停止后在后台统一混音/转码。
    ///
    /// 七条硬性约定，都是排查到的实际故障换来的：
    /// 1. 采集格式默认取端点自身的混音格式，绝不硬编码 48000Hz/2声道。
    ///    理由要说准（2026-10-15 在真端点上量过，推翻了我自己早先的推测）：往 44100Hz/单声道 的
    ///    录制端点硬塞 48k/16bit/立体声，IsFormatSupported(Shared) 返回 False，但 StartRecording 照样成功，
    ///    1.2 秒里照样收到 222584 字节（≈该客户端格式应有的量）；对蓝牙 A2DP 播放端点做 loopback 也一样。
    ///    所以这条的风险是"内容格式与端点真实格式不一致、多轨之间容易错位"，
    ///    不是"启动失败"，也不是"一启动就报 0x80070490"，更不是 10-14 那次两轨全 0 的元凶。
    ///    现在只有用户显式打开「强制使用固定录音格式」且端点确实支持该格式时才套用。
    /// 2. 麦克风流是本次会话的主人，系统声音只是附属：某一路挂不上或中途因端点重建死掉，
    ///    只丢掉那一路，不拖垮整段录音。
    /// 3. 采集对象的释放（NAudio 内部会 Join 采集线程）一律放到独立线程执行，
    ///    绝不在其自身的 RecordingStopped 回调里释放，否则会自锁。
    /// 4. 通话时对方声音走的是 Communications 角色端点；它和 Multimedia 角色不是同一个设备时，
    ///    只抓 Multimedia 会得到一条静音轨（表现为"录音里没有对方声音"）。所以两个角色分别各挂一路。
    /// 5. 编码/混音全部放在停止之后的后台线程，音频线程上只做入队。
    /// 6. 蓝牙多点(手机+PC)回切会把端点销毁重建：默认设备变更/设备移除事件必须被看见，
    ///    麦克风或播放端点死掉后要在同一会话内重开一段继续录，而不是把整段录音掐断。
    ///    每一段各自一条临时轨（<see cref="CaptureTrack"/>），混音时一起叠回去。
    /// 7. "采集器启动成功"不等于"录到东西"：现场日志里有一通 24 秒的微信通话，两路都报启动成功，
    ///    结束时两个文件都不存在（录音概况: 系统声文件=无 麦克风文件=无）。这种失败必须当场说给用户看，
    ///    不能等挂断以后靠"没有文件"反推 —— 见 <see cref="ArmNoDataCheck"/> 那条 5 秒自检。
    ///    同时混音阶段绝不能因为某条轨没落地就整个抛异常（旧版就是 Could not find file 直接掀掉收尾）。
    /// </summary>
    public class Recorder
    {
        public enum AudioFormat
        {
            MP3,
            WAV
        }

        private enum TrackKind
        {
            /// <summary>本端麦克风（会话主人）</summary>
            Microphone,
            /// <summary>对方声音：播放端点 loopback</summary>
            SystemSound
        }

        private struct AudioChunk
        {
            public byte[] Buffer;
            public int BytesRecorded;
            /// <summary>
            /// 直接带上轨对象，而不是下标：录音中途会因端点重建追加新轨，
            /// 写入线程按下标去读一个正在被添加的 List 是会读到脏元素甚至抛异常的。
            /// </summary>
            public CaptureTrack Track;
        }

        /// <summary>一路采集（麦克风或 loopback）的完整生命周期。一段 = 一个采集对象 + 一个临时文件。</summary>
        private sealed class CaptureTrack
        {
            public TrackKind Kind;
            public string Label = "";
            /// <summary>独立文件后缀，例如 _speaker / _microphone</summary>
            public string RoleSuffix = "";
            public Role Role = Role.Multimedia;
            /// <summary>同类轨里的第几段（重连一次就多一段，文件名要能区分）</summary>
            public int Segment = 1;
            /// <summary>采集对象由本类持有，释放必须在别的线程上做</summary>
            public MMDevice? Device;
            public string DeviceId = "";
            public WasapiCapture? Capture;
            public WaveFileWriter? Writer;
            /// <summary>这一路的数据写进哪一份会话级队列（创建这条轨时所属的那一通，不是"当前"那一通）</summary>
            public WriteSession? Sink;
            public string TempPath = "";
            public string FinalPath = "";
            /// <summary>已成功启动且未被摘除</summary>
            public bool Alive;
            /// <summary>
            /// 这条轨的善后（关写入器 / 释放采集器 / 删临时文件）已经归谁负责。
            /// 收尾线程与新会话准备线程都在锁内"查一眼再置位"，所以同一条轨永远只有一个认领者。
            /// </summary>
            public bool CleanupClaimed;
            /// <summary>已写入队列、等待落到 Writer 的字节数（用于判断是否有内容）</summary>
            public long BytesQueued;

            public bool IsLoopback => Kind == TrackKind.SystemSound;
        }

        private readonly object _lockObject = new();
        private readonly Logms _logms;
        private volatile bool _isRecording;
        private volatile bool _isPaused;
        private volatile bool _finalized;
        private volatile bool _finalizeStarted;
        // 用户主动停止：用于区分"用户停止"和"端点被系统拆掉"
        private volatile bool _stoppingByUser;
        private DateTime _recordingStartTime;
        private string _softwareName = "录音器";
        private string _savePath = "";

        /// <summary>当前会话的全部音轨（麦克风段 + 系统声音段），队列按下标路由</summary>
        private readonly List<CaptureTrack> _tracks = new();

        private string _outputMixedFileName = "";
        private string _outputMicrophoneFileName = "";
        private string _mixedBasePath = "";
        /// <summary>
        /// 临时音轨文件名的会话命名空间：混音成品名精确到秒，同一秒里挂断又重拨时两通的
        /// _mixedBasePath 会一模一样，于是上一通残留的 .sys1.tmp.wav 与这一通的正是同一个文件 ——
        /// 两路写入器抢同一个文件、上一通的清理还会把这一通正在写的临时轨删掉。
        /// 每通一个递增后缀，跨会话就不可能撞名（进程内单调，不参与文件名以外的任何逻辑）。
        /// </summary>
        private int _tempScope;
        private int _tempSeq;
        private int _microphoneSegments;
        private AudioFormat _selectedFormat;

        /// <summary>
        /// 本通录音开始时定格的输出格式。停止后用户可能马上改格式，而收尾/混音还在后台跑，
        /// 那时再读 _selectedFormat 就会出现扩展名与实际编码不一致（.mp3 里写 WAV 内容）。
        /// </summary>
        private AudioFormat _sessionFormat;

        /// <summary>
        /// 一次会话的写入线程三件套：队列 + 取消位 + 退场信号。
        /// 曾经是三个共享字段，于是上一通的收尾（它要"停掉写入线程再关文件"）读到的却是
        /// 下一通刚建的 _writeCts —— 一 Cancel 就把下一通正在录音的写入线程停掉了：
        /// 采集还在跑、字节还在涨，文件却不再前进，界面上"正在录音"，成品是空的或干脆没有
        /// （实测连打两通时有一通没落地）。改成按会话持有，收尾只能停自己那一份。
        /// </summary>
        private sealed class WriteSession
        {
            public readonly ConcurrentQueue<AudioChunk> Queue = new();
            public readonly CancellationTokenSource Cts = new();
            public readonly ManualResetEventSlim Finished = new(false);
        }

        // 当前会话的写入组件（每通新建一个，绝不复用）
        private volatile WriteSession? _writeSession;
        /// <summary>
        /// 还没停干净的写入组件。只有"这一通已经不在录了"的时候才会批量清理：
        /// PrepareSession 开头就被 _isRecording 挡住，所以走到批量回收这一步时列表里
        /// 只可能是没人管的孤儿线程（例如会话一条轨都没建起来就失败了）。
        /// </summary>
        private readonly List<WriteSession> _openWriteSessions = new();

        // 重连节流：端点反复重建时不能无限重开，否则一次通话能刷出上百条轨
        private int _microphoneRecoverAttempts;
        private int _systemRecoverAttempts;
        private volatile bool _recoverInFlight;

        /// <summary>"快试配额用尽，改长间隔探针"这句提示每个会话只说一次</summary>
        private volatile bool _micPatientNoticeLogged;

        /// <summary>
        /// 有一个启动请求正在"登记会话"（含打开设备那段耗时）。锁外做设备初始化期间，
        /// 用它挡住第二个并发启动请求，避免两个请求互相踩同一条会话；
        /// 调用方的重复通知则由 RecordingService 的启动闸口挡住。
        /// </summary>
        private volatile bool _sessionBeginInFlight;

        /// <summary>
        /// 已经被收尾"认领"、但还没真正把设备句柄放开的音轨路数。
        /// 为什么不能只看 <c>_isRecording</c>：RequestFinalize 在锁里第一件事就是把
        /// _isRecording 置 false，而采集器本体是在后台一个个有界释放的，还要几百毫秒到几秒。
        /// 现场日志（2026-10-16 01:18 那轮连打两通）实测：上一通 63ms 就"看起来收完尾了"，
        /// 可它的系统声音采集器直到 2250ms 之后才放开 —— 这期间新一通的 loopback 正卡在
        /// 同一个端点上打不开（01:18:27.403 请求 → 01:18:29.326 才启动，等了 1.9 秒）。
        /// 两个 WASAPI 客户端同时挤在刚切换过的蓝牙免提端点上，就是"这通录不到声音"
        /// 和"找不到元素 0x80070490"的直接来源。
        /// </summary>
        private int _releasesInFlight;

        /// <summary>
        /// "哪一通"正在挂载系统声音（0 = 没人挂）。必须记到会话号，不能只记一个 bool：
        /// 挂一路 loopback 要几百毫秒到几秒（蓝牙回切、上一通的采集器还没放开时更久），
        /// 只记 bool 的话，上一通那次挂到一半的请求会让这一通听见"已经有人在挂了"就直接返回成功，
        /// 而那次挂载自己随后发现会话不对就退出了 —— 结果这一通从头到尾没有对方声音，
        /// 日志上还写着"系统声音采集已启动"。现场表现就是"这通只录到我自己的声音"。
        /// </summary>
        private int _systemAttachSession;

        /// <summary>
        /// 本通是否明确"只录麦克风"（策略=仅麦克风）。
        /// 旧实现里 SkipSystemSoundCapture 只写一行日志，之后任何一次默认播放设备变更
        /// 都会把系统声音又挂回来——用户选了"仅麦克风"，实际仍在录对方声音。
        /// </summary>
        private volatile bool _systemCaptureSkipped;

        /// <summary>
        /// 已经排班、还没跑完的"按角色补挂系统声音"。
        /// 键里带会话号：上一通迟到的任务只能销自己那一班的账，不会把这一通刚认领的
        /// 名额抹掉——否则停止回调与端点事件同时到达时，同一角色会被挂出两条轨、音量翻倍。
        /// </summary>
        private readonly HashSet<(int Session, Role Role)> _systemRecoveryScheduled = new();

        /// <summary>
        /// 等下一次麦克风探针时用的唤醒信号：系统真的把端点还回来时（默认设备变更事件）
        /// 由事件立刻把这一班提前，而不是非等满几秒/几十秒——恢复快慢就看这一步。
        /// </summary>
        private readonly ManualResetEventSlim _micRecoverySignal = new(false);
        /// <summary>最近一次等待结果：系统到底有没有默认录制端点</summary>
        private volatile bool _micEndpointExists = true;

        /// <summary>
        /// 上一次真正录到声音的那台设备的"设备名"（不是端点名）。
        /// 默认录制指针坏掉时靠它找回同一台设备重建后的新端点，并且存了盘，
        /// 所以"关掉软件重开"之后依然认得该找谁。
        /// </summary>
        private string _lastCaptureDeviceName = "";

        /// <summary>
        /// 降级会话：本次没有麦克风轨，只录对方声音。
        /// 蓝牙多点回切后系统可能暂时没有默认录制端点，这时候"录不到本端"远好过"整段录不上"。
        /// </summary>
        private volatile bool _microphoneOptional;

        /// <summary>把设备相关委托交给宿主的后台调度器；没有注入时自己起一条后台线程</summary>
        private readonly Action<Action>? _deviceWorkMarshaler;

        /// <summary>录音会话结束（文件句柄已释放；混音转码在后台继续）</summary>
        public event EventHandler? RecordingStopped;

        /// <summary>
        /// 采到 0 字节（采集器活着但系统不送数据）时的现场提示。
        /// 由 <see cref="RecordingService"/> 转成用户可见的降级通知。
        /// </summary>
        public event EventHandler<string>? NoAudioDataDetected;

        /// <summary>
        /// 收尾时有一路采集端点没能在预算内放开：录音本身已经完成，但蓝牙耳机可能暂时还回不到高音质通道。
        /// 由 <see cref="RecordingService"/> 转成用户看得见的提示，别让人以为"助手把耳机卡住了"。
        /// </summary>
        public event EventHandler<string>? EndpointMayBeHeld;

        public Recorder(Logms logms, AudioFormat selectedFormat, Action<Action>? deviceWorkMarshaler = null)
        {
            _logms = logms;
            _selectedFormat = selectedFormat;
            _deviceWorkMarshaler = deviceWorkMarshaler;
        }

        public void UpdateAudioFormat(AudioFormat newFormat)
        {
            _selectedFormat = newFormat;
        }

        /// <summary>
        /// 真正开始过的会话数。调用方用它判断"这次会话是不是我开起来的"：
        /// StartMicrophone 在"已经有会话"时也返回 true，照返回值直接发通知就会重复通知
        /// （实测快捷键与通话窗口事件同时到时，Started 会发两次）。
        /// </summary>
        public int SessionCount => _sessionCount;

        private int _sessionCount;

        private int _staleTimersIgnored;

        /// <summary>
        /// 被"已经不是本次会话"挡下来的排队动作次数。
        /// 现场日志里它不是 0 就说明确实发生过"上一通话的延时动作排到了下一通话"，
        /// 只是没让它生效（实测过一次：旧版这个漏洞会把刚开始的通话中途掐死，成品从 70KB 掉到 23KB）。
        /// </summary>
        public int StaleTimersIgnored => Volatile.Read(ref _staleTimersIgnored);

        /// <summary>
        /// 排班时记住 _sessionCount，回来时必须还是同一次会话才允许动。
        /// 只看 _isRecording/_finalized/_stoppingByUser 是不够的：新会话的 PrepareSession 会把它们全部重置，
        /// 于是旧会话留下的延时动作会把它当成"还在录音、还没收尾、没人请求停止"而对新一通电话下手。
        /// </summary>
        private bool SameSessionAs(int session)
        {
            if (_sessionCount == session) return true;
            Interlocked.Increment(ref _staleTimersIgnored);
            return false;
        }

        /// <summary>当前仍有数据的系统声音路数（0 即仅麦克风模式）</summary>
        public int SystemSoundTrackCount => CountAlive(TrackKind.SystemSound);

        /// <summary>当前是否已挂载系统声音采集</summary>
        public bool IsCapturingSystemSound => SystemSoundTrackCount > 0;

        /// <summary>麦克风这一路当前是否活着（重连成功后会重新变 true）</summary>
        public bool IsMicrophoneAlive => CountAlive(TrackKind.Microphone) > 0;

        /// <summary>
        /// 已经请求停止、但停止回调还没落地的那一段。
        /// 界面和录音服务都不能把这一段当成"还在录音"，否则挂断后立刻重拨的新一通会被
        /// "当前已在录音中，忽略本次启动请求"挡掉——实测这就是"这通没文件、界面还在录"的源头。
        /// </summary>
        public bool IsStoppingPreviousSession
        {
            get
            {
                lock (_lockObject)
                {
                    return _isRecording && _stoppingByUser;
                }
            }
        }

        /// <summary>
        /// 还有几路采集器已经被收尾认领、但还没从设备上放开。
        /// 供启动前的有界等待与自检读取（故意不取会话锁：认领那一步正抱着锁，
        /// 这里再取锁就会被设备释放的排队请求挡住）。
        /// </summary>
        public int ReleasesInFlight => Volatile.Read(ref _releasesInFlight);

        /// <summary>有一次失败的挂载尝试已经交给收尾那一侧清理的次数（自检与用例都读它）</summary>
        public int FailedAttemptsHandedToFinalize => System.Threading.Interlocked.CompareExchange(ref _failedAttemptsHandedToFinalize, 0, 0);
        private int _failedAttemptsHandedToFinalize;

        /// <summary>
        /// 有一次会话正在"登记+开采集设备"的那段里（实测 2~3 秒，端点被占用时更久）。
        /// 这段时间 _isRecording 还是 false，界面层的 IsRecording() 判断看不到它——
        /// 挂断正好落在里面的话，停止请求必须照样转进来（见 RecordingService.StopRecording），
        /// 否则这通会在设备开好那一刻正常开始，而再也没人来停它：麦克风被本进程一直占着，
        /// 而 ✕ 只是隐藏到托盘，这个状态会跟着原进程活到真正退出。
        /// </summary>
        public bool IsBeginningSession => Volatile.Read(ref _startPending) > 0 || SessionBeginClaimed;

        private bool SessionBeginClaimed
        {
            get
            {
                lock (_lockObject)
                {
                    return _sessionBeginInFlight;
                }
            }
        }

        private int CountAlive(TrackKind kind)
        {
            lock (_lockObject)
            {
                int n = 0;
                foreach (var track in _tracks)
                {
                    if (track.Alive && track.Kind == kind) n++;
                }

                return n;
            }
        }

        // ------------------------------------------------------------------
        // 启动
        // ------------------------------------------------------------------

        /// <summary>一次式启动（麦克风 + 系统声音），不做协议切换等待；供"策略=双路同时"使用。</summary>
        public bool StartRecording(string savePath, string softwareName, out string errorMessage)
        {
            if (!StartMicrophone(savePath, softwareName, out errorMessage)) return false;
            AttachSystemSoundCapture(out _);
            return true;
        }

        /// <summary>
        /// 阶段一：只启动麦克风采集。
        /// 蓝牙场景下"打开免提采集端点"会触发 A2DP→免提 切换并重建播放端点，
        /// 所以系统声音必须等切换完成后再按当时的默认播放设备重新挂载。
        /// </summary>
        /// <summary>
        /// "有人已经按下通话、正在开录"的对外可见性。原来只有 <see cref="_sessionBeginInFlight"/>
        /// （在等上一通收尾 + 打环境快照**之后**才置位），于是这段最长几秒的窗口里
        /// IsBeginningSession 是 false、IsRecording 也是 false —— 挂断落在这里时服务层直接不转停止请求，
        /// 会话随后 BeginSession 成功，变成一通没人能停的录音（麦克风一直被本进程占着）。
        /// 现在进入这两个启动入口就先计数，计数>0 就算"正在建立会话"。
        /// </summary>
        private int _startPending;

        /// <summary>
        /// 有一次挂断正好落在"上一通已收尾、这一通还在建立"的那段里。
        /// PrepareSession 会复位 _stoppingByUser，靠它本身传不了这个信息，所以另存一份，
        /// 由本次启动尝试的收尾统一消费（见 StartMicrophone/StartLoopbackOnly 的 finally）。
        /// </summary>
        private volatile bool _stopArrivedDuringStart;

        public bool StartMicrophone(string savePath, string softwareName, out string errorMessage)
        {
            Interlocked.Increment(ref _startPending);
            try
            {
                return StartMicrophoneCore(savePath, softwareName, out errorMessage);
            }
            finally
            {
                Interlocked.Decrement(ref _startPending);
                ConsumeStopArrivedDuringStart();
            }
        }

        /// <summary>
        /// 一次启动尝试结束（无论成败）就把"这段里来过的挂断"结清：
        /// 该拒绝的会话已经被 BeginSession 拒掉并回收，标志再留着会把以后每一通都拒绝掉。
        /// </summary>
        private void ConsumeStopArrivedDuringStart()
        {
            if (!_stopArrivedDuringStart) return;
            _stopArrivedDuringStart = false;
            lock (_lockObject)
            {
                _stoppingByUser = false;
            }
        }

        private bool StartMicrophoneCore(string savePath, string softwareName, out string errorMessage)
        {
            errorMessage = string.Empty;

            // 挂断之后立刻重拨（实测连打两通就会撞上）：StopRecording 只是"请求停止"，
            // _isRecording 要等麦克风的停止回调（或那 5 秒看门狗）才落地。这一段里它仍然是 true，
            // 照老写法这里会直接"忽略本次启动请求"并返回 true —— 于是这一通电话根本没开录，
            // 而它的结束事件又落在一个已经在收尾的会话上，结果就是"这通没有文件、界面还显示在录音"。
            // 先有界地等上一通真正收完尾（等待期间绝不抱着锁）。
            WaitForPreviousSessionToRelease(softwareName);

            // 环境快照必须在拿锁之前打：PrepareSession 整段都在锁里，而这份快照要读端点表
            //（Debug 等级下全量枚举本机要 3 秒）。抱在锁里=界面线程和停止快捷键排在三秒后面（实测 2953ms）。
            LogRunEnvironment(softwareName);

            // 锁只保护状态位和会话登记那一小段。等端点(最长 DeviceWaitMs)、开 IAudioClient、
            // 建临时文件这些都发生在通话正在建立的那一刻，抱着锁做就等于让界面线程和停止快捷键
            // 排在设备初始化后面（实测被抱锁的挂载卡住 433ms，端点重建时会更久）。
            bool claimed = false;
            lock (_lockObject)
            {
                if (_isRecording && !_stoppingByUser)
                {
                    // 目标状态已满足：窗口监控可能重复触发，按成功处理，避免重复弹通知
                    // 界面只保留「录音服务」那一条，这里进文件
                    _logms.LogDetail("当前已在录音中，忽略本次启动请求", softwareName);
                    return true;
                }

                if (_sessionBeginInFlight)
                {
                    _logms.LogDetail("已有另一个启动请求正在建立录音会话，本次跳过", softwareName);
                    return true;
                }

                if (!PrepareSession(savePath, softwareName, out errorMessage))
                {
                    // 空错误串=已在录音中，按成功处理；非空=保存目录不可用，必须回失败
                    return string.IsNullOrEmpty(errorMessage);
                }

                _sessionBeginInFlight = true;
                claimed = true;
            }

            try
            {
                if (!OpenMicrophoneTrack(out errorMessage, waitForDevice: true))
                {
                    // 等端点/开设备这 2~3 秒里用户可能已经挂断了（挂断的停止请求会把 _stoppingByUser 置上，
                    // 等待循环里的 shouldAbort 因此提前退出）。这种情况不是故障：不能报"初始化麦克风失败"，
                    // 更不能让调用方接着去走降级启动——那等于给一通已经不存在的电话再挂采集器、再发一条无用通知。
                    if (_stoppingByUser || _finalized)
                    {
                        errorMessage = SessionEndedBeforeStart;
                        _logms.LogDetail("采集设备还没开好时这通电话已经挂断，按「通话在设备就绪前结束」处理，不报启动失败",
                            _softwareName);
                        AbortSession();
                        return false;
                    }

                    // 麦克风是会话主人：它起不来就没有"录音"这回事，明确失败并回收全部资源。
                    // 调用方可以接着改走 StartLoopbackOnly，先把对方声音录上。
                    _logms.LogError($"{errorMessage}；当前录制端点={CurrentEndpointDescription(DataFlow.Capture)}",
                        _softwareName);
                    AbortSession();
                    return false;
                }

                if (!BeginSession())
                {
                    // 端点打开期间这通电话已经结束了：把刚打开的采集回收干净，别留下僵尸会话
                    errorMessage = SessionEndedBeforeStart;
                    AbortSession();
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"初始化麦克风采集失败: {ex.Message}";
                _logms.LogError($"初始化麦克风采集时发生异常: {ex.Message}", _softwareName, ex);
                AbortSession();
                return false;
            }
            finally
            {
                if (claimed)
                {
                    lock (_lockObject)
                    {
                        _sessionBeginInFlight = false;
                    }
                }
            }
        }

        /// <summary>
        /// 降级启动：麦克风端点当前拿不到时，先只录对方声音。
        /// 蓝牙多点回切后系统可能短时间没有默认录制端点，"少一路"远好过"整段通话没有录音"；
        /// 录制端点回来后 <see cref="HandleEndpointChange"/> 会把麦克风轨自动补上。
        /// </summary>
        public bool StartLoopbackOnly(string savePath, string softwareName, out string errorMessage)
        {
            Interlocked.Increment(ref _startPending);
            try
            {
                return StartLoopbackOnlyCore(savePath, softwareName, out errorMessage);
            }
            finally
            {
                Interlocked.Decrement(ref _startPending);
                ConsumeStopArrivedDuringStart();
            }
        }

        private bool StartLoopbackOnlyCore(string savePath, string softwareName, out string errorMessage)
        {
            // 同上：上一通刚挂断还在收尾时，不能因为"看起来在录音"就把这一通报成"已降级启动成功"却什么都不录
            WaitForPreviousSessionToRelease(softwareName);

            // 同 StartMicrophone：环境快照不能抱在会话锁里（PrepareSession 整段都在锁里）
            LogRunEnvironment(softwareName);

            lock (_lockObject)
            {
                if (_sessionBeginInFlight)
                {
                    // 另一个请求正在开麦克风会话（正抱着设备初始化那段耗时）：
                    // 这里不能再 PrepareSession，否则会把它的会话登记踩掉
                    _logms.LogDetail("已有另一个启动请求正在建立录音会话，本次降级启动跳过", softwareName);
                    errorMessage = string.Empty;
                    return true;
                }

                if (!PrepareSession(savePath, softwareName, out errorMessage))
                {
                    // 已在录音中(空错误)按成功处理；保存目录不可用时 errorMessage 非空，调用方要当失败
                    return string.IsNullOrEmpty(errorMessage);
                }

                _microphoneOptional = true;
                if (!BeginSession())
                {
                    // 这里 BeginSession 之前还没有打开任何采集器，拒绝时不需要额外回收
                    errorMessage = SessionEndedBeforeStart;
                    return false;
                }

                errorMessage = "麦克风不可用，已降级为只录对方声音";
                _logms.LogWarning("本次未能挂载麦克风采集，先只录制对方声音；录制端点恢复后会自动补上本端声音", _softwareName);
                return true;
            }
        }

        /// <summary>
        /// 有界地等上一通把设备放开，等待期间不持锁。
        /// 判据是"还有几路采集器被认领了但没释放完"（<see cref="_releasesInFlight"/>），
        /// 不是 _isRecording —— 后者在收尾一开始就翻了，设备还占着的时候它已经是 false 了，
        /// 拿它当判据等于不等（实测：日志写着"等待上一通收尾用了 63ms"，
        /// 上一通的采集器却还要 2250ms 才放开，这两秒多里两通电话的客户端在同一个端点上打架）。
        /// 只有在"已经请求停止、或还有人在释放"时才等；真的还在录（没请求停止）时立刻返回，
        /// 由调用方按"已在录音中"处理。等不到也照样开始新一通：宁可让上一通的释放线程在后台慢慢收尾，
        /// 也不能因为"看起来还在录音"就把刚接起来的电话判成不录 —— 实测过这种误判的现场：
        /// 连打两通时第二通既没有文件，也没有结束通知，界面上还显示在录音。
        /// 上一通残留的音轨/写入线程由 PrepareSession 的认领快照与残留回收接走，不会漏释放。
        /// </summary>
        private void WaitForPreviousSessionToRelease(string softwareName)
        {
            bool stopping = _isRecording && _stoppingByUser;
            int pendingAtEntry = Volatile.Read(ref _releasesInFlight);
            if (!stopping && pendingAtEntry <= 0) return;

            int budgetMs = GetIntSetting("上一通收尾等待毫秒", 2500);
            long startedAt = Environment.TickCount64;
            while (Environment.TickCount64 - startedAt < budgetMs)
            {
                if (!(_isRecording && _stoppingByUser) && Volatile.Read(ref _releasesInFlight) <= 0) break;
                Thread.Sleep(25);
            }

            long spent = Environment.TickCount64 - startedAt;
            int stillPending = Volatile.Read(ref _releasesInFlight);
            bool stillStopping = _isRecording && _stoppingByUser;
            if (stillPending > 0)
                _logms.LogWarning($"上一通挂断 {spent}ms 后仍有 {stillPending} 路采集器没放开设备，本次照旧开始录音"
                    + "（两通的客户端挤在同一个端点上，是免提切换后录不到声音、或报「找不到元素 0x80070490」的直接来源；"
                    + $"这种提示连着出现，就把程序目录 appsettings.json 里的「上一通收尾等待毫秒」调大些，例如 4000，改完下一通电话就生效，不用重启）"
                    + $"| 此刻端点会话: 播放={AudioDeviceScanner.EndpointSessions(DataFlow.Render)}"
                    + $" 录制={AudioDeviceScanner.EndpointSessions(DataFlow.Capture)}", softwareName);
            else if (stillStopping)
                _logms.LogWarning($"上一通请求停止后 {spent}ms 停止回调还没回来，本次照旧开始录音"
                    + "（上一通的采集器与临时文件交给残留回收处理）", softwareName);
            else if (spent > 60)
                _logms.LogDetail($"等待上一通放开设备用了 {spent}ms（进来时还有 {pendingAtEntry} 路在释放），随后开始本次录音",
                    softwareName);
        }

        /// <summary>
        /// 建立一次会话：复位状态、确认保存目录、算好各条输出文件名、起写入线程。
        /// 返回 false 有两种：errorMessage 为空 = 已经在录音中（窗口监控会重复触发，按成功处理）；
        /// errorMessage 非空 = 保存目录不可用这类硬失败，调用方必须按失败处理。
        /// </summary>
        private bool PrepareSession(string savePath, string softwareName, out string errorMessage)
        {
            errorMessage = string.Empty;

            if (_isRecording && !_stoppingByUser)
            {
                // 目标状态已满足：界面只保留「录音服务」那一条，这里进文件
                _logms.LogDetail("当前已在录音中，忽略本次启动请求", softwareName);
                return false;
            }

            _softwareName = string.IsNullOrWhiteSpace(softwareName) ? "录音器" : softwareName;
            _savePath = savePath;

            // 保存目录不在就先补上：配置里指的路径可能早被删掉（临时目录最容易被清），
            // 而临时 wav 用 FileMode.Create 直接打开，缺目录只会抛 DirectoryNotFoundException，
            // 用户看到的却是"初始化录音源时发生异常"，根本猜不到是没目录。
            try
            {
                if (!Directory.Exists(savePath)) Directory.CreateDirectory(savePath);
            }
            catch (Exception ex)
            {
                errorMessage = $"录音保存目录不可用: {savePath}（{ex.Message}），请在设置里重新选择保存位置";
                _logms.LogError(errorMessage, _softwareName);
                return false;
            }

            _finalized = false;
            _finalizeStarted = false;
            // 只有在"这次建立期间没来过挂断"时才清停止标志，否则 BeginSession 会照常开成一通没人停的录音
            if (!_stopArrivedDuringStart) _stoppingByUser = false;
            _recoverInFlight = false;
            _micPatientNoticeLogged = false;
            _microphoneOptional = false;

            // 上一通的音轨/线程如果还没善后完，绝不能直接 Clear() 把引用丢掉：
            // 收尾是在别的线程上有界等待释放的，这期间 _isRecording 已经是 false，新会话就能进到这里。
            // 1) 先把上一通那一份写入组件停干净（此时 _writeSession 还是它的，新的一份在下面才建）：
            //    线程和队列不该跨通话累积，而且它一停才能确定"没人再往那些 Writer 里写"。
            // 2) 再按"没人认领"把残留音轨摘成快照，交给同一套有界释放；
            //    释放本体放到后台线程，绝不在这把锁里等设备（锁里抱设备初始化是这里反复踩过的坑）。
            //    实测 100 轮随机并发：修之前 1 轮留下 2 条还活着的采集器、5 轮把 .tmp.wav 漏在磁盘上。
            var stragglers = ClaimTracksForCleanup();
            CloseAllOpenWriteSessions();
            if (stragglers.Count > 0)
            {
                var stragglerList = stragglers;
                bool scheduled = false;
                try
                {
                    long stragglerBytes = stragglerList.Sum(t => t.BytesQueued);
                    _logms.LogWarning(
                        $"新会话开始前，上一通还有 {stragglers.Count} 条音轨没人善后（已采 {stragglerBytes} 字节），" +
                        "它们没走完收尾混音、无法再归到某一通电话，先回收资源再继续", _softwareName);
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            // 停写入线程也一起放进来：这些音轨在认领那一刻就只归这次回收管了，
                            // 顺序照旧是"先停写入 → 删临时文件 → 放开设备"，锁里一段都不留。
                            DisposeWriters(stragglerList, "临时轨(残留)");
                            DeleteTempTracks(stragglerList);
                            ReleaseTracks(stragglerList, "上一通残留");
                        }
                        finally
                        {
                            CountReleaseFinished(stragglerList);
                        }
                    });
                    scheduled = true;
                }
                finally
                {
                    // 账是在 ClaimTracksForCleanup 里挂的。这一步要是没排出去（统计或日志本身抛了），
                    // 就得当场销账：否则 _releasesInFlight 只涨不落，之后每一通电话开头都白等满预算，
                    // 还每次都留下一行"仍有 N 路采集器没放开设备"的假提示。
                    if (!scheduled) CountReleaseFinished(stragglerList);
                }
            }

            _tracks.Clear();
            _tempSeq = 0;
            _microphoneSegments = 0;
            _microphoneRecoverAttempts = 0;
            _systemRecoverAttempts = 0;
            _systemCaptureSkipped = false;
            _lastCaptureDeviceName = ReadLastCaptureDeviceName();

            // 定格本通的输出格式：停止后用户可能马上改格式，而收尾/混音还在后台跑。
            _sessionFormat = _selectedFormat;
            string ext = ExtOf(_sessionFormat);
            _outputMixedFileName = Utils.GenerateFilename(savePath, _softwareName + "_mixed", ext);
            _outputMicrophoneFileName = Utils.GenerateFilename(savePath, _softwareName + "_microphone", ext);
            _mixedBasePath = Path.ChangeExtension(_outputMixedFileName, null)!
                             + ".t" + Interlocked.Increment(ref _tempScope);

            _logms.LogDetail($"录音启动请求: 标识={_softwareName}, 保存目录={savePath}, 输出格式={_sessionFormat}",
                _softwareName);
            // 运行环境快照不在这里打：它要读端点表，而本方法整段是抱着会话锁跑的。
            // 调用方在进入锁之前用 LogRunEnvironment(softwareName) 打同一份信息。

            // 每通一套写入组件：上一通的收尾只会停上一通那一份，绝不可能掐掉这一通的落盘线程
            var ws = new WriteSession();
            _writeSession = ws;
            lock (_openWriteSessions)
            {
                _openWriteSessions.Add(ws);
            }

            _ = Task.Run(() => WriteLoop(ws));
            return true;
        }

        /// <summary>
        /// 宣布本次会话开始。返回 false 表示"打开设备的这段时间里通话已经结束了"，调用方必须回收资源。
        /// 绝不能在这种情况下把 _isRecording 置回 true：那会留下"已经收尾却自称在录音"的僵尸会话 ——
        /// StopRecording 开头就是 if (_finalized) return，于是它再也停不下来，
        /// 之后每一通电话的启动都会被"当前已在录音中"挡掉，直到进程真正退出（而 ✕ 只是隐藏到托盘）。
        /// 实测：30 次"打开设备期间挂断"里有 4 次踩中，随后 18 次启动全被挡住。
        /// </summary>
        private bool BeginSession()
        {
            lock (_lockObject)
            {
                if (_finalized || _stoppingByUser)
                {
                    _logms.LogWarning(
                        "通话在采集设备就绪之前就已经结束，本次不开始录音（否则会留下没人能停的僵尸会话，之后每一通电话都录不上）",
                        _softwareName);
                    return false;
                }

                _isRecording = true;
                GlobalsVariables.是否正在录音 = true;
                _isPaused = false;
                _recordingStartTime = DateTime.Now;
                _sessionCount++;
            }

            Utils.通话监控次数add();
            ArmNoDataCheck();
            return true;
        }

        /// <summary>给调用方识别"设备还没就绪这通电话就结束了"这种情况，不该按启动失败弹通知</summary>
        public const string SessionEndedBeforeStart = "通话在采集设备就绪之前已经结束";

        public static bool IsEndedBeforeStart(string? message) =>
            !string.IsNullOrEmpty(message) && message == SessionEndedBeforeStart;

        /// <summary>
        /// 现场日志（2026-10-14 那通 24 秒的真实微信通话）里最难发现的一种失败：
        /// 两路采集都"启动成功"，停止时也写了"文件已保存"，但整个过程一个字节都没收到，
        /// 结果就是"助手说在录、其实什么都没录到"，用户要到挂断之后才发现。
        /// 所以会话开始后就定期自检一次字节数：采集器是活的却收不到数据包，
        /// 说明这一路端点根本没在送数据（免提端点被通话软件独占是最常见的原因），当场就把话说清楚。
        /// </summary>
        private void ArmNoDataCheck()
        {
            int checkMs = GetIntSetting("无数据检查延迟毫秒", 5000);
            if (checkMs <= 0) return;

            int session = _sessionCount;
            _ = Task.Delay(checkMs).ContinueWith(_ =>
            {
                try
                {
                    // 只对"还是我这一次会话"生效：换了会话或已经收尾就不许多嘴
                    if (!SameSessionAs(session) || _finalized || _stoppingByUser) return;
                    string? notice = CheckNoAudioData(checkMs);
                    if (notice == null) return;
                    _logms.LogWarning(notice, _softwareName);
                    _logms.LogWarning(BuildNoDataEvidence(), _softwareName);
                    NoAudioDataDetected?.Invoke(this, notice);
                }
                catch (Exception ex)
                {
                    _logms.LogWarning($"无数据自检失败: {ex.Message}", _softwareName);
                }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// 本次会话各音轨到目前为止收到的字节数，并据此判断是否"采集器活着却收不到数据"。
        /// 返回 null 表示一切正常（或还判断不了）。公开出来是为了能被自动化测到，
        /// 也让现场只看这一行就知道是哪一侧被饿住了。
        /// </summary>
        public string? CheckNoAudioData(int elapsedMs)
        {
            bool micExists = false, systemExists = false, anyAlive = false;
            long micBytes = 0, systemBytes = 0;

            lock (_lockObject)
            {
                foreach (var track in _tracks)
                {
                    bool isMic = track.Kind == TrackKind.Microphone;
                    // 重连中途的死轨也算"这一路本该有声音"：它有过内容就要纳入判断
                    if (isMic)
                    {
                        micExists |= true;
                        micBytes += track.BytesQueued;
                    }
                    else
                    {
                        systemExists |= true;
                        systemBytes += track.BytesQueued;
                    }

                    anyAlive |= track.Alive;
                }
            }

            return DescribeNoData(anyAlive, micExists, micBytes, systemExists, systemBytes, elapsedMs);
        }

        /// <summary>判断规则与措辞单独拆出来，便于把现场那组数字原样喂进来验证</summary>
        /// <summary>
        /// "录到 0 字节"那一刻的现场证据：本会话每路音轨挂在哪个端点、系统现在把四个角色分别指到哪个端点、
        /// 活动/未激活的蓝牙录音端点各是什么状态。它存在的唯一目的是回答现场最难的那个问题——
        /// 助手抓的端点和通话正在用的端点到底是不是同一个。只在自检触发时调用（枚举端点要几百毫秒），
        /// 而且本来就在工作线程上，不碰界面。做成 public 是为了能被自动化测直接验到内容。
        /// </summary>
        public string BuildNoDataEvidence()
        {
            var lines = new List<string> { "无数据现场快照:", "  本会话音轨=" + TrackSnapshot() };

            var roles = new[]
            {
                new { Flow = DataFlow.Capture, Role = Role.Console, Tag = "录制/Console" },
                new { Flow = DataFlow.Capture, Role = Role.Communications, Tag = "录制/Communications" },
                new { Flow = DataFlow.Render, Role = Role.Multimedia, Tag = "播放/Multimedia" },
                new { Flow = DataFlow.Render, Role = Role.Communications, Tag = "播放/Communications" }
            };
            foreach (var r in roles)
            {
                try
                {
                    using var device = AudioDeviceScanner.OpenDefault(r.Flow, r.Role);
                    var info = AudioDeviceScanner.Describe(device);
                    string fmt = info.FormatUnavailable
                        ? "格式不可读"
                        : $"{info.SampleRate}Hz/{info.Channels}ch/{info.BitsPerSample}bit/{info.Encoding}";
                    lines.Add($"  {r.Tag}={info.FriendlyName} | {fmt} | 蓝牙={info.IsBluetooth} 免提={info.IsHandsFree}"
                        + (device == null ? "" : $" | 会话={AudioDeviceScanner.SessionsOf(device)}"));
                }
                catch (Exception ex)
                {
                    lines.Add($"  {r.Tag}=读取失败({ex.GetType().Name})");
                }
            }

            try { lines.Add("  活动录音设备=" + AudioDeviceScanner.ActiveInventory(DataFlow.Capture)); }
            catch (Exception ex) { lines.Add("  活动录音设备=读取失败(" + ex.GetType().Name + ")"); }

            // 这一行要逐台读系统里所有端点（本机 51 台实测 3 秒），和全量设备表是同一类重取证：
            // 拿不到单飞标志就跳过并写明原因，绝不和"正在收尾/正在开设备"的那一路抢音频栈。
            try
            {
                if (!TryClaimHeavyForensics())
                {
                    lines.Add("  未激活蓝牙录音端点=跳过（此刻已有一份全量端点枚举在跑，诊断不抢设备）");
                }
                else
                {
                    try { lines.Add("  未激活蓝牙录音端点=" + AudioDeviceScanner.InactiveBluetoothInventory(DataFlow.Capture)); }
                    finally { ReleaseHeavyForensics(); }
                }
            }
            catch (Exception ex) { lines.Add("  未激活蓝牙录音端点=读取失败(" + ex.GetType().Name + ")"); }

            try
            {
                string problem = AudioDeviceScanner.DescribeCaptureDefaultProblem();
                if (!string.IsNullOrEmpty(problem)) lines.Add("  录制端点问题=" + problem);
            }
            catch (Exception ex) { lines.Add("  录制端点问题=读取失败(" + ex.GetType().Name + ")"); }

            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>本会话每一路音轨现在挂在哪个端点上、收了多少字节</summary>
        private string TrackSnapshot()
        {
            var parts = new List<string>();
            lock (_lockObject)
            {
                foreach (var t in _tracks)
                {
                    string endpoint = string.IsNullOrEmpty(t.DeviceId)
                        ? "无端点"
                        : $"{t.DeviceId} 现在={EndpointNow(t.DeviceId)}";
                    parts.Add($"{t.Label}[{(t.Alive ? "活" : "已摘")}, {t.BytesQueued}B, {endpoint}]");
                }
            }

            return parts.Count == 0 ? "(本会话没有音轨)" : string.Join(" ; ", parts);
        }

        internal static string? DescribeNoData(bool anyTrackAlive, bool micTrackExists, long micBytes,
            bool systemTrackExists, long systemBytes, int elapsedMs)
        {
            // 还没有任何一路活着的采集器（例如仍在等端点、或降级后正在重连），此时判断没有意义
            if (!anyTrackAlive) return null;

            int seconds = Math.Max(1, elapsedMs / 1000);
            long total = micBytes + systemBytes;

            if (total <= 0)
                return
                    $"{seconds} 秒内一个字节都没录到：采集器都启动成功了，但系统一直没往这些端点上送数据包。" +
                    "最常见的原因是通话软件独占了蓝牙免提端点，或助手拿到的端点和通话正在用的不是同一个。" +
                    "这一通电话现在录下去也是空的，可以先挂断再重拨一次试试。";

            if (micTrackExists && micBytes <= 0)
                return $"{seconds} 秒内没有录到本端(麦克风)声音：这一路采集器是活的但没收到数据，" +
                       (systemBytes > 0 ? "只有对方声音会被录进去。" : "对方声音那一路也还没有数据。");

            // 这里故意不再判"只有系统声音一侧为 0"：loopback 在播放端点的音频图没被激活时
            // 可以整整几秒一个包都不给（本机 2026-10-15 实测：2.5 秒时系统侧 0 字节、之后正常出数据），
            // 桌面上没人放声音时这是常态，当故障提示给用户就是误报。
            // 对方声音到底录上没有，结尾那行"录音概况: …有效音轨: 麦克风=N段 系统声音=M段"说得更准。
            return null;
        }

        /// <summary>启动失败时回收会话资源：先停写入线程并关闭文件句柄，再删临时文件；采集器放到别的线程释放（Dispose 会 Join 采集线程）</summary>
        private void AbortSession()
        {
            // 状态位和全局标志在同一次持锁里一起改：它们必须同时被看见，
            // 否则中间那一瞬间"标志说没在录、_isRecording 说在录"，热键与界面就会各信一边。
            lock (_lockObject)
            {
                _isRecording = false;
                GlobalsVariables.是否正在录音 = false;
                _microphoneOptional = false;
            }
            // 认领一次、全程只用这份快照：半途插进来的新会话不该被这次回收误伤，
            // 反过来这次没回收干净的轨也会被下一次 PrepareSession 当作残留收走。
            var session = ClaimTracksForCleanup();
            // 只停"这一通自己的"写入线程：从音轨上取，不读当前字段——这里半途可能已经有下一通
            // 把 _writeSession 换掉了，按字段停会把下一通正在录音的落盘线程掐死。
            // 一条轨都还没建起来就失败的情况这份快照是空的，那个写入线程留给下一次
            // PrepareSession 的残留回收（它会先停掉当时还在跑的那一份再建新的）。
            CloseWriteSession(session.FirstOrDefault(t => t.Sink != null)?.Sink);
            DisposeWriters(session, "临时轨");
            DeleteTempTracks(session);
            _ = DisposeSourcesOnWorker(session);
        }

        /// <summary>
        /// 打开一路麦克风采集并挂进本次会话。启动时和端点被重建后的重连用同一个方法。
        /// 外面这一层只管一件事：端点"存在但正在重建"时激活会直接抛异常（现场最常见的就是
        /// 0x80070490 找不到元素、0x88890004 设备已失效 —— 正是蓝牙 A2DP↔免提 回切的那一刻），
        /// 以前这种异常和"这台麦克风真的坏了"按同一种失败处理：整通电话直接不录。
        /// 现在按原有等待预算重试几次（每次重新解析默认端点、找回重建后的新端点），
        /// 总耗时不超过 录音设备等待毫秒，绝不抱着锁等。
        /// </summary>
        private bool OpenMicrophoneTrack(out string errorMessage, bool waitForDevice)
        {
            string lastError = string.Empty;
            int attempts = 0;
            int fullBudgetMs = waitForDevice ? Math.Max(0, DeviceWaitMs()) : 0;

            bool Open(int attempt, int waitBudget)
            {
                attempts = attempt;
                // 关键：重试那几次也必须"带着剩下的预算去等端点回来"，而不是空手再戳一下。
                // 蓝牙回切时端点常常先消失几百毫秒再以新 ID 回来；若第二次改成不等，
                // 读到的是"没有可用设备"这类非临时错误，循环会提前收——反而把重试废掉。
                // 预算由 OpenMicrophoneWithRetry 逐次给（第一次=全额，之后=剩余）。
                return OpenMicrophoneTrackOnce(out lastError, waitBudget, waitForDevice);
            }

            bool ok = OpenMicrophoneWithRetry(
                Open,
                () => lastError,
                () => Volatile.Read(ref _stoppingByUser) || Volatile.Read(ref _finalized),
                IsTransientMicrophoneOpenFailure,
                fullBudgetMs,
                Math.Max(100, DevicePollMs()),
                MicOpenAttempts(),
                msg => _logms.LogWarning(msg, _softwareName));

            errorMessage = lastError;
            if (!ok && attempts > 1)
            {
                _logms.LogError($"麦克风录制在 {attempts} 次尝试后仍未开成: {lastError}", _softwareName);
            }

            return ok;
        }

        /// <summary>
        /// 开麦克风的重试本体。抽成静态、把"这一次到底成不成/错误文本/要不要停/是不是临时故障/
        /// 这一次给了多少等待预算"全部做成参数，是为了能被用例直接驱动（真机上没法稳定制造一次端点重建，
        /// 而这段循环写错代价是"整通电话没录"或"挂断后还在重试"）。
        /// 规则：只重试临时故障；总耗时不超过 budgetMs；最多 maxAttempts 次（含第一次）；
        /// 一旦会话已结束或用户已挂断，立刻停手。
        /// </summary>
        public static bool OpenMicrophoneWithRetry(
            Func<int, int, bool> attempt,
            Func<string> lastError,
            Func<bool> mustStop,
            Func<string?, bool> isTransient,
            int budgetMs,
            int pollMs,
            int maxAttempts,
            Action<string>? notice)
        {
            long deadline = Environment.TickCount64 + Math.Max(0, budgetMs);
            int executed = 0;

            while (true)
            {
                executed++;
                int waitBudget = executed == 1
                    ? Math.Max(0, budgetMs)
                    : Math.Max(0, (int)(deadline - Environment.TickCount64));
                if (attempt(executed, waitBudget)) return true;

                // 会话已经收尾、或用户在这几次尝试之间挂了断：绝不能再试，
                // 否则又会造出一通"设备开好了但没人来停"的录音
                if (mustStop()) return false;

                string error = lastError() ?? string.Empty;
                if (!isTransient(error)) return false;

                if (executed >= maxAttempts)
                {
                    notice?.Invoke($"录制端点连续 {executed} 次都落在重建里，本次按启动失败处理: {error}");
                    return false;
                }

                long left = deadline - Environment.TickCount64;
                if (left <= 0)
                {
                    notice?.Invoke($"录制端点在 {budgetMs}ms 预算内试了 {executed} 次仍在重建，本次按启动失败处理: {error}");
                    return false;
                }

                int sleep = (int)Math.Min(Math.Max(1, pollMs), left);
                notice?.Invoke($"录制端点正在重建（第 {executed} 次尝试: {error}），{sleep}ms 后重新解析端点再试");
                Thread.Sleep(sleep);
            }
        }

        /// <summary>
        /// "激活设备时抛异常"里，哪些错误码说明端点只是正在被系统重建（值得再试一次），
        /// 而不是这台设备真的不能用。判据只认 HRESULT，不认中文文案：文案随系统语言变。
        /// </summary>
        public static bool IsTransientMicrophoneOpenFailure(string? message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            if (!message.StartsWith(OpenMicExceptionPrefix)) return false;
            return HasTransientOpenHResult(message);
        }

        /// <summary>
        /// 只按 HRESULT 判断"这个错误是不是端点正在被系统重建"。
        /// 系统声音(loopback)那一路的失败消息带着各路自己的名字，没有统一前缀，所以它按这条判据
        /// 决定要不要重试；麦克风那条另外要求前缀，免得把无关错误当临时的。
        /// </summary>
        public static bool HasTransientOpenHResult(string? message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            string lower = message.ToLowerInvariant();
            foreach (string code in TransientOpenHResults)
            {
                if (lower.Contains(code)) return true;
            }

            return false;
        }

        private const string OpenMicExceptionPrefix = "初始化麦克风采集失败";

        /// <summary>实测会出现在蓝牙/USB 端点重建过程中的 HRESULT（小写比较）</summary>
        public static readonly string[] TransientOpenHResults =
        {
            "0x88890004",   // AUDCLNT_E_DEVICE_INVALIDATED：端点已经被换掉
            "0x8889000a",   // AUDCLNT_E_DEVICE_IN_USE：通话软件正独占这个端点
            "0x8889002a",   // AUDCLNT_E_RESOURCES_INVALIDATED
            "0x80070490",   // ERROR_NOT_FOUND：现场那条"找不到元素"，端点还没回来
            "0x80070002",   // ERROR_FILE_NOT_FOUND
            "0x80070005",   // E_ACCESSDENIED：重建过程中权限视图还没稳定
            "0x8007001f",   // ERROR_GEN_FAILURE：USB 音频类设备重枚举时最常见
        };

        /// <summary>一次开录最多试几轮（含第一次）的默认值；实际值读配置「麦克风开录尝试次数」。</summary>
        public const int MicOpenMaxAttempts = 4;

        private int MicOpenAttempts() => Math.Max(1, GetIntSetting("麦克风开录尝试次数", MicOpenMaxAttempts));

        private bool OpenMicrophoneTrackOnce(out string errorMessage, int waitMsBudget, bool isInitialStart)
        {
            int waitMs = Math.Max(0, waitMsBudget);
            int pollMs = DevicePollMs();

            // 设置里手动指定的优先录音设备：先按它找。
            // 配置值为 "设备名||端点名"（兼容老配置的单个名字）：先按端点名精确找，
            // 同一物理设备上的"麦克风/立体声混音/线路输入"因此能区分开；
            // 蓝牙回切后端点名变了，再按物理设备名找回重建后的新端点。
            MMDevice? device = null;
            Role usedRole = Role.Console;
            string preferred = PreferredCaptureDeviceName();
            SplitPreferredDevice(preferred, out string preferredDevice, out string preferredName);
            string preferredDisplay = preferredName.Length > 0 ? preferredName : preferredDevice;
            bool preferredUnavailable = false;
            if (preferred.Length > 0)
            {
                device = AudioDeviceScanner.FindPreferredEndpoint(DataFlow.Capture, preferredDevice, preferredName);
                if (device != null)
                {
                    var preferredInfo = AudioDeviceScanner.Describe(device);
                    _logms.LogDetail(
                        $"按设置使用优先录音设备: {preferredInfo.FriendlyName}[{preferredInfo.MixDescription}]",
                        _softwareName);
                }
                else
                {
                    // 设备没插 / 正被手机占用时不能直接判失败：照常回退系统默认，
                    // 否则用户忘带耳机就整通录不上。
                    preferredUnavailable = true;
                    _logms.LogDetail(
                        $"设置里指定的优先录音设备「{preferredDisplay}」当前不可用，回退到系统默认录音设备",
                        _softwareName);
                }
            }

            EndpointWaitResult wait;
            if (device != null)
            {
                _micEndpointExists = true;
                wait = new EndpointWaitResult { Exists = true, Activated = true };
            }
            else
            {
                wait = AudioDeviceScanner.WaitForDefault(
                    DataFlow.Capture, Role.Console, waitMs, pollMs,
                    onAttempt: msg => _logms.LogDetail($"录制端点等待: {msg}", _softwareName),
                    shouldAbort: () => _stoppingByUser || _finalized);

                // 记下来"到底是没有默认录制端点"还是"有但正在重建"：前者说明设备被手机占走了，
                // 后者才值得短时间内再试一次
                _micEndpointExists = wait.Exists;
                device = wait.Device;
            }

            // 默认指针是死的，但同一台设备往往已经以新端点 ID 回到电脑上：
            // 先按物理设备名找回它（端点名可能跟着变），再退回按端点显示名匹配。
            if (device == null && (!string.IsNullOrWhiteSpace(_lastCaptureDeviceName)
                                   || !string.IsNullOrWhiteSpace(wait.LastDeviceName)))
            {
                device = AudioDeviceScanner.FindReplacementEndpoint(
                    DataFlow.Capture, _lastCaptureDeviceName, wait.LastDeviceName);
                if (device != null)
                {
                    var found = AudioDeviceScanner.Describe(device);
                    _logms.LogWarning(
                        "默认录制端点已失效，找回同一台设备重建后的新端点: " +
                        $"{found.FriendlyName}[{found.MixDescription}] " +
                        $"（按设备={_lastCaptureDeviceName} / 按端点={wait.LastDeviceName}）",
                        _softwareName);
                }
            }

            // 默认角色(Console)拿不到端点时的第二道兜底：改试通信角色。
            // 蓝牙多点回切后，Windows 经常只把"默认通信设备"指回耳机，而"默认设备"
            // 还停在已被销毁的旧端点上——微信用的是通信角色，所以它能正常打，
            // 助手却在同一时刻报 0x80070490，而且重开软件、重连蓝牙都改不动。
            // 只接受蓝牙端点：换成笔记本内置麦克风会悄悄改变录音内容，
            // 那种"换一台设备"的行为仍然由「端点丢失时改用其他录音设备」显式开启。
            string communicationError = string.Empty;
            if (device == null)
            {
                MMDevice? communication = AudioDeviceScanner.OpenDefault(
                    DataFlow.Capture, Role.Communications, out string? communicationOpenError);
                communicationError = communicationOpenError ?? string.Empty;

                if (communication != null)
                {
                    var communicationInfo = AudioDeviceScanner.Describe(communication);
                    bool usable = !communicationInfo.FormatUnavailable
                                  && communicationInfo.IsBluetooth
                                  && AudioDeviceScanner.Activatable(communication);
                    if (usable)
                    {
                        device = communication;
                        usedRole = Role.Communications;
                        // 通信角色确实有端点：后续麦克风再断时按正常节奏重试，
                        // 不要因为"Console 角色没有默认设备"就退到 8 秒一次的慢探针。
                        _micEndpointExists = true;
                        _logms.LogWarning(
                            "默认录制端点(Console 角色)不可用，已回退到通信角色端点: " +
                            $"{communicationInfo.FriendlyName}[{communicationInfo.MixDescription}]",
                            _softwareName);
                    }
                    else
                    {
                        communication.Dispose();
                        _logms.LogDetail(
                            "通信角色端点不可作为回退（只接受蓝牙端点）: " +
                            $"{communicationInfo.FriendlyName} 蓝牙={communicationInfo.IsBluetooth} " +
                            $"格式可用={!communicationInfo.FormatUnavailable}",
                            _softwareName);
                    }
                }
            }

            if (device == null && AllowAlternativeCaptureDevice())
            {
                device = AudioDeviceScanner.FindActiveAlternative(DataFlow.Capture, null);
                if (device != null)
                {
                    _logms.LogWarning(
                        $"默认录制端点不可用，已按设置改用其它录制设备: {AudioDeviceScanner.Describe(device).FriendlyName}",
                        _softwareName);
                }
            }

            var info = AudioDeviceScanner.Describe(device);
            if (device == null || info.FormatUnavailable)
            {
                errorMessage = (isInitialStart
                    ? "未找到可用的麦克风(录制)设备"
                    : "重连时未找到可用的麦克风(录制)设备") + $"[{wait.LastError}, 轮询{wait.Rounds}轮/激活{wait.Activations}次]"
                    + (string.IsNullOrEmpty(communicationError) ? "" : $"；通信角色={communicationError}")
                    + (preferredUnavailable ? $"；设置里的优先录音设备「{preferredDisplay}」当前不可用" : "")
                    + BuildMissingMicHint(alternativeAvailable: device == null && HasAlternativeCaptureDevice(),
                                          fallbackOn: AllowAlternativeCaptureDevice());
                device?.Dispose();
                return false;
            }

            _logms.LogDetail($"麦克风端点: {info}（角色={usedRole}）", _softwareName);

            var track = new CaptureTrack
            {
                Kind = TrackKind.Microphone,
                Label = _microphoneSegments == 0 ? "麦克风" : $"麦克风(重连第{_microphoneSegments}段)",
                RoleSuffix = "_microphone",
                Role = usedRole,
                Segment = _microphoneSegments + 1,
                Device = device,
                DeviceId = info.Id
            };

            lock (_lockObject)
            {
                // 恢复路径可能正好赶上会话收尾：这时候再挂一条新轨就没人给它关文件了
                if (_finalized)
                {
                    device.Dispose();
                    errorMessage = "会话已结束，取消本次麦克风挂载";
                    return false;
                }

                _microphoneSegments++;
                track.Segment = _microphoneSegments;
                track.TempPath = $"{_mixedBasePath}.mic{_microphoneSegments}.tmp.wav";
                track.FinalPath = _microphoneSegments == 1
                    ? _outputMicrophoneFileName
                    : Utils.GenerateFilename(_savePath, $"{_softwareName}_microphone{_microphoneSegments}",
                        ExtOf(_sessionFormat));
                track.Sink = _writeSession;
                _tracks.Add(track);
            }

            try
            {
                StartTrackCapture(track, info);
                // 本端麦克风已经真正挂上：本次会话回归正常模式，不再按"只录对方声音"的降级会话处理，
                // 否则后面系统声音那几路全掉时会把仍在录的麦克风会话提前收尾。
                _microphoneOptional = false;
                RememberCaptureDevice(info.DeviceName);
                _logms.LogDetail(
                    $"麦克风采集中已启动: 设备={info.FriendlyName}, 采集格式={Describe(track.Capture!.WaveFormat)}",
                    _softwareName);
                errorMessage = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"初始化麦克风采集失败: {ex.Message}";
                _logms.LogError(
                    $"初始化麦克风采集时发生异常: {ex.Message} | 端点={info.FriendlyName} 状态={info.State} " +
                    $"混音格式={info.MixDescription} ID={info.Id}",
                    _softwareName, ex);
                DetachTrack(track, closeWriter: true);
                UnwindFailedMicrophoneAttempt(track);
                return false;
            }
        }

        /// <summary>
        /// 阶段二：挂载系统声音(loopback)采集。
        /// 每次重新解析当时的默认播放设备：蓝牙免提切换后 Multimedia 角色可能已从 A2DP 换成免提端点。
        /// Multimedia 与 Communications 两个角色指向不同设备时分别挂一路——通话中对方声音走 Communications，
        /// 只抓 Multimedia 会得到一条静音轨。
        /// 任一路失败都不让整段录音失败，只少那一路。
        /// </summary>
        public bool AttachSystemSoundCapture(out string errorMessage)
        {
            errorMessage = string.Empty;

            // 策略=仅麦克风：后续的端点事件、降级补挂都从这里统一挡住
            if (_systemCaptureSkipped)
            {
                errorMessage = "已按设置仅录制麦克风(本端)声音，跳过系统声音采集";
                return false;
            }

            // 会话锁只用来改状态，绝不抱着它去解析端点、开 IAudioClient：
            // 实测抱着锁挂载系统声音时，另一个线程问一句 IsRecording() 都要等 433ms，
            // 端点正在重建时这里能拖到几秒，停止快捷键和界面就会跟着卡住。
            int myAttachSession;
            lock (_lockObject)
            {
                if (!_isRecording || _finalized)
                {
                    errorMessage = "麦克风未处于采集状态，跳过系统声音采集";
                    return false;
                }

                if (IsCapturingSystemSound) return true;
                if (_systemAttachSession == _sessionCount)
                {
                    // 同一通的第二个请求（快捷键、通话窗口事件、延迟策略可能同时到）：
                    // 等它那一次挂完就行，不要挂出第二份重复音轨把音量叠一层。
                    _logms.LogDetail("本通已有另一个系统声音挂载请求在进行，本次跳过", _softwareName);
                    return true;
                }
                // 不同一通（或没人）在挂：这一通必须自己挂上，不能被别人的"正在挂"打发走
                myAttachSession = _sessionCount;
                _systemAttachSession = myAttachSession;
            }

            try
            {
                var candidates = BuildRenderCandidates();
                foreach (var (role, label, roleSuffix) in candidates)
                {
                    int attachedBefore = SystemSoundTrackCount;
                    _lastSystemAttachError = null;
                    AttachOneTrack(role, label, roleSuffix);
                    if (SystemSoundTrackCount > attachedBefore) continue;

                    // 对方声音这一路以前失败就整通放弃：蓝牙回切时默认播放设备正是从 A2DP 换成
                    // 免提（或换回来）的那台，激活会抛 0x88890004/0x80070490 这类"端点正在重建"，
                    // 用户看到的就是"这通电话里对方的声音没录上"。现在按麦克风同一套规则重试：
                    // 只重试临时故障、共用 录音设备等待毫秒 预算、挂断/收尾立刻停手、次数封顶。
                    // 每次重试都重新解析该角色的默认设备，因为重建后端点 ID 会变。
                    string lastError = _lastSystemAttachError ?? string.Empty;
                    if (!HasTransientOpenHResult(lastError)) continue;

                    OpenMicrophoneWithRetry(
                        (attempt, waitBudget) =>
                        {
                            // 循环本身按预算 sleep；这里只负责"再解析一次、再挂一次"
                            _lastSystemAttachError = null;
                            AttachOneTrack(role, label, roleSuffix);
                            return SystemSoundTrackCount > attachedBefore;
                        },
                        // 只能用这一次尝试自己留下的原因。以前写的 `?? lastError` 会把第一次
                        // 那个临时错误文本一直带着：后续尝试即使已经变成"设备真没了"这类非临时
                        // 失败（不抛异常，所以这一次没留下任何原因），循环也会误判成"还在重建"
                        // 继续白等预算，而这段时间正挤着本通的系统声音挂载认领。
                        () => _lastSystemAttachError ?? string.Empty,
                        () => Volatile.Read(ref _stoppingByUser) || Volatile.Read(ref _finalized),
                        HasTransientOpenHResult,
                        Math.Max(0, DeviceWaitMs()),
                        Math.Max(100, DevicePollMs()),
                        MicOpenAttempts(),
                        msg => _logms.LogWarning(msg + "（" + label + "）", _softwareName));
                }
            }
            finally
            {
                lock (_lockObject)
                {
                    // 只销自己那一通的账：上一通迟到的 finally 不能把这一通的认领抹掉，
                    // 否则同一通的两个请求会各自挂一份。
                    if (_systemAttachSession == myAttachSession) _systemAttachSession = 0;
                }
            }

            if (SystemSoundTrackCount == 0)
            {
                errorMessage = "未能挂载任何系统声音采集，本次录音只包含麦克风(本端)声音";
                _logms.LogWarning(errorMessage, _softwareName);
                return false;
            }

            // 界面上只需要知道"对方声音这一路有了"，具体挂了哪几个端点、什么格式留在文件里
            _logms.LogMessage($"系统声音采集已启动: {SystemSoundTrackCount} 路", _softwareName);
            return true;
        }

        /// <summary>
        /// 挂载过程中会话已经结束：把这一路当场拆掉，绝不能留在 _tracks 里。
        /// 收尾只释放它快照那一刻看到的音轨，之后加进来的那条不会有人再释放
        /// —— 采集器和它的临时 wav 句柄一直开着（实测：混音因此 IOException、成品丢失，
        /// 下一通电话的启动还会被"当前已在录音中"挡住）。
        /// </summary>
        private bool SessionEndedWhileAttaching(CaptureTrack track, int armedSession)
        {
            bool dead;
            lock (_lockObject)
            {
                dead = _finalized || !_isRecording || _sessionCount != armedSession;
                if (dead) _tracks.Remove(track);
            }

            if (!dead) return false;
            if (_sessionCount != armedSession) Interlocked.Increment(ref _staleTimersIgnored);

            _logms.LogWarning(
                $"{track.Label}挂载完成时本次会话已经结束（或早已是下一通电话），已立即拆掉这一路" +
                "（否则会留下没人释放的采集器和文件句柄，还会把上一通的声音混进下一通）",
                _softwareName);
            DetachTrack(track, closeWriter: false);
            var capture = track.Capture;
            var device = track.Device;
            track.Capture = null;
            track.Device = null;
            _ = Task.Run(() =>
            {
                try { capture?.StopRecording(); } catch { }
                try { capture?.Dispose(); } catch { }
                try { device?.Dispose(); } catch { }
                // 采集线程退出去后 Writer 才安全，这里统一关掉它的文件句柄
                DisposeSafe(track.Writer, track.Label + "临时轨(迟到)");
                track.Writer = null;
            });
            return true;
        }


        /// <summary>需要挂载哪些播放端点：Multimedia 必挂；Communications 与它不是同一设备时额外挂一路</summary>
        private List<(Role role, string label, string roleSuffix)> BuildRenderCandidates()
        {
            var list = new List<(Role, string, string)> { (Role.Multimedia, "系统声音", "_speaker") };

            // 先只比较两个角色的端点 ID，设备对象随后由 AttachOneTrack 各自重新打开，这里一律释放，
            // 避免把多媒体/通讯角色搞成同一路重复采集（重复采集会让音量翻倍并产生两条相同音轨）
            string? multimediaId = null;
            string? communicationsId = null;
            try
            {
                using var mm = AudioDeviceScanner.OpenDefault(DataFlow.Render, Role.Multimedia);
                multimediaId = mm?.ID;
            }
            catch
            {
            }

            try
            {
                using var cm = AudioDeviceScanner.OpenDefault(DataFlow.Render, Role.Communications);
                communicationsId = cm?.ID;
            }
            catch
            {
            }

            bool differentDevice = !string.IsNullOrEmpty(multimediaId)
                                   && !string.IsNullOrEmpty(communicationsId)
                                   && multimediaId != communicationsId;

            if (differentDevice)
            {
                list.Add((Role.Communications, "通话声音(Communications 角色)", "_call"));
                _logms.LogDetail(
                    $"检测到 Multimedia({multimediaId}) 与 Communications({communicationsId}) 指向不同设备，额外挂载一路通话声音采集",
                    _softwareName);
            }

            return list;
        }

        /// <summary>挂载单路系统声音采集；失败只跳过这一路</summary>
        /// <summary>最近一次系统声音挂载失败的原因文本（只用来判"是不是端点在重建、值不值得重试"）</summary>
        private string? _lastSystemAttachError;

        private void AttachOneTrack(Role role, string label, string roleSuffix)
        {
            // 记住"这次挂载是为哪一通电话发起的"：端点慢的时候（实测蓝牙 A2DP 的 loopback
            // 启动要几秒）这一路可能挂到下一通里去。光看 _finalized/_isRecording 认不出来 ——
            // 下一通的 PrepareSession 会把它们重置成"正在录音"，于是这条上一通发起的轨就混进新会话：
            // 它带着新会话的临时文件名（同名会让两路写入器抢同一个文件）、它的声音混进下一通的成品，
            // 而它的采集器要等下一通收尾才被释放。
            int armedSession = SessionCount;

            MMDevice? device = AudioDeviceScanner.OpenDefault(DataFlow.Render, role);
            var info = AudioDeviceScanner.Describe(device);
            if (device == null || info.FormatUnavailable)
            {
                _logms.LogWarning($"{label}未挂载(设备不可用): {info.FriendlyName}", _softwareName);
                device?.Dispose();
                return;
            }

            _logms.LogDetail($"{label}端点: {info}", _softwareName);

            int segment;
            string tempPath;
            string finalPath;
            var track = new CaptureTrack
            {
                Kind = TrackKind.SystemSound,
                Label = label,
                RoleSuffix = roleSuffix,
                Role = role,
                Device = device,
                DeviceId = info.Id
            };

            lock (_lockObject)
            {
                // 只数真正活着的同角色轨：失败尝试留下的死轨也要站在 _tracks 里
                // （收尾才负责回收，3.9.34 起故意不在失败分支摘表）。以前按全部数，
                // 一次失败尝试会把重试成功的那一路成为第 2 段 —— 成品文件名多个 2、
                // 与其临时轨编号也分错。段号必须只看活轨。
                segment = _tracks.Count(t => t.Role == role && t.Kind == TrackKind.SystemSound && t.Alive) + 1;
                track.Segment = segment;
                tempPath = $"{_mixedBasePath}.sys{NewTempSeq()}.tmp.wav";
                finalPath = Utils.GenerateFilename(_savePath,
                    segment == 1 ? _softwareName + roleSuffix : $"{_softwareName}{roleSuffix}{segment}",
                    ExtOf(_sessionFormat));
                track.Sink = _writeSession;
                _tracks.Add(track);
            }

            track.TempPath = tempPath;
            track.FinalPath = finalPath;

            if (SessionEndedWhileAttaching(track, armedSession)) return;

            try
            {
                StartTrackCapture(track, info);
                _logms.LogDetail(
                    $"{label}采集(loopback)已启动: 设备={info.FriendlyName}, 采集格式={Describe(track.Capture!.WaveFormat)}",
                    _softwareName);
                // 端点慢的时候（实测蓝牙 A2DP 的 loopback 启动/释放都要几秒）
                // 这一路完全可能"挂完的时候本次会话已经收尾完了"：收尾只释放它当时看到的轨，
                // 这条后来加进去的轨就再也没人释放 —— 采集器和它的临时 wav 句柄一直开着，
                // 结果是混音读不到自己的临时文件（IOException）而丢掉成品，还会把会话状态搅乱挡住下一通电话。
                if (SessionEndedWhileAttaching(track, armedSession)) return;
            }
            catch (Exception ex)
            {
                _logms.LogWarning(
                    $"{label}采集启动失败(其余音轨继续): {ex.Message} | 端点={info.FriendlyName} 状态={info.State} " +
                    $"混音格式={info.MixDescription} ID={info.Id}", _softwareName);
                _lastSystemAttachError = ex.Message;
                // 只 DetachTrack：这条失败轨仍然留在 _tracks 里，由原有的收尾/清理机器
                // 释放它的采集器与端点引用、处理它的临时文件。上一版在这里擅自摘表 + 删临时轨，
                // 收尾那一刻的快照已经握着这条轨，于是读到被删掉的文件 —— S13 整通没有成品。
                DetachTrack(track, closeWriter: true);
            }
        }

        /// <summary>明确不采集系统声音（策略=仅麦克风）时调用</summary>
        public void SkipSystemSoundCapture(string reason)
        {
            // 必须落成状态：只写一行日志的话，之后任意一次默认播放设备变更都会
            // 通过 HandleEndpointChange 把系统声音重新挂上，"仅麦克风"等于没设置。
            _systemCaptureSkipped = true;
            _logms.LogWarning($"本次不采集系统声音(仅录制麦克风): {reason}", _softwareName);
        }

        // ------------------------------------------------------------------
        // 采集对象创建（麦克风与 loopback 共用）
        // ------------------------------------------------------------------

        /// <summary>
        /// 建采集器 → 定格式 → 开临时轨文件 → 挂事件 → 启动。
        /// 任何一步抛异常都由调用方摘掉这一路，绝不让整段录音失败（麦克风首段除外）。
        /// </summary>
        private void StartTrackCapture(CaptureTrack track, AudioEndpointInfo info)
        {
            if (track.Device == null) throw new InvalidOperationException("采集轨没有绑定端点对象");

            track.Capture = track.IsLoopback
                ? new WasapiLoopbackCapture(track.Device)
                : new WasapiCapture(track.Device);

            // NAudio 在 StartRecording 里才 Initialize 音频客户端，所以这里改 WaveFormat 仍然有效；
            // 但共享模式下换格式是"逼系统重建端点音频图"的高风险动作，必须先确认端点支持。
            WaveFormat? forced = ResolveForcedFormat(info);
            if (forced != null)
            {
                if (AudioDeviceScanner.SupportsFormat(track.Device, forced))
                {
                    track.Capture.WaveFormat = forced;
                }
                else
                {
                    _logms.LogWarning(
                        $"已忽略「强制使用固定录音格式」: {info.FriendlyName} 自报不支持 {Describe(forced)}，" +
                        "实测这种不匹配不会报错、照样能启动并收到数据，但内容格式与端点真实格式不一致（多轨之间容易错位），" +
                        "改为跟随设备混音格式",
                        _softwareName);
                }
            }

            WarnIfFormatMismatch(track.Capture.WaveFormat, info, track.Label);

            track.Writer = new WaveFileWriter(track.TempPath, track.Capture.WaveFormat);
            track.Capture.DataAvailable += (s, e) =>
            {
                track.BytesQueued += e.BytesRecorded;
                Enqueue(e, track);
            };
            track.Capture.RecordingStopped += (s, e) => OnTrackStopped(track, e);
            track.Capture.StartRecording();
            track.Alive = true;
        }

        // ------------------------------------------------------------------
        // 采集回调
        // ------------------------------------------------------------------

        private void Enqueue(WaveInEventArgs e, CaptureTrack track)
        {
            // 只进这一路自己那通电话的队列：字段版本会在下一通开始后还把上一通的数据排进新队列
            var ws = track.Sink;
            var queue = ws?.Queue;
            if (queue == null || _isPaused || e.BytesRecorded <= 0) return;
            // 落盘线程已经收工了还继续入队 = 无界内存泄漏（一路 loopback 实测约 384KB/s）。
            // 收尾的释放超时是"故意放弃等待"的（ReleaseOne 到点就走，不能让一路卡死的采集器拖死整通），
            // 可那之后采集线程还在送数据包，而这通的队列已经没人消费了。
            if (ws!.Finished.IsSet) return;   // Finished 是 ManualResetEventSlim：写入线程收工才置位

            var buffer = new byte[e.BytesRecorded];
            Array.Copy(e.Buffer, buffer, e.BytesRecorded);
            queue.Enqueue(new AudioChunk { Buffer = buffer, BytesRecorded = e.BytesRecorded, Track = track });
        }

        private void WriteLoop(WriteSession ws)
        {
            int writeFailures = 0;
            try
            {
                while (!ws.Cts.Token.IsCancellationRequested || !ws.Queue.IsEmpty)
                {
                    if (ws.Queue.TryDequeue(out var chunk))
                    {
                        try
                        {
                            // Writer 会在该路被摘除时置空，这里读一次局部引用即可
                            WaveFileWriter? writer = chunk.Track?.Writer;
                            writer?.Write(chunk.Buffer, 0, chunk.BytesRecorded);
                        }
                        catch (Exception ex)
                        {
                            // 单次写入失败不中断整个录音，但一次都不许是静默的：
                            // "采集器满速、界面上在录、成品却是空的"这类现场，证据就落在这里。
                            if (writeFailures++ == 0)
                                _logms.LogWarning(
                                    $"落盘失败(首次): {ex.GetType().Name}: {ex.Message} " +
                                    $"音轨={chunk.Track?.Label ?? "未知"} 文件={Path.GetFileName(chunk.Track?.TempPath ?? "")}",
                                    _softwareName);
                        }
                    }
                    else
                    {
                        Thread.Sleep(5);
                    }
                }
            }
            finally
            {
                if (writeFailures > 1)
                    _logms.LogWarning($"本次会话落盘共失败 {writeFailures} 次（首次已单独记录）", _softwareName);

                // 这里绝不能再抢 _lockObject：启动失败路径是"持有锁的状态下等本线程收尾"，
                // 抢锁会让写入线程卡在 finally 里、调用方卡在 Wait(5000) 上，
                // 实测把界面线程白冻 5.9 秒（这段时间窗口事件/设备事件全收不到）。
                // WaveFileWriter.Dispose 本身就会 flush 并回填 WAV 头，收尾时一定会走到。
                ws.Finished.Set();
            }
        }

        /// <summary>
        /// 任一采集轨停止。麦克风是会话主人，但它死了不等于会话该结束：
        /// 蓝牙多点回切会把免提端点销毁重建，这时候应该重开一段继续录，而不是把通话录音掐断。
        /// 此处不释放采集对象（回调可能跑在该采集线程上，Dispose 会 Join 自己）。
        /// </summary>
        private void OnTrackStopped(CaptureTrack track, StoppedEventArgs e)
        {
            // 已经摘掉的轨再收到一次停止回调（失败挂载、停止与释放竞态都会出现）必须直接忽略：
            // 不然会被当成一次新的断线，白烧掉一次重连配额——配额只有 5 次，
            // 真等到蓝牙回切那次反而没得用了。
            if (!track.Alive) return;

            // 这条轨到底是哪一通的要按它创建时那一份写入组件来判断，不能看全局状态位：
            // 上一通的采集器完全可能在这一通已经开始之后才报告停止（实测"挂断立刻重拨"就是这个顺序）。
            // 那时候 _stoppingByUser/_isRecording/_finalized 说的都是新一通的状态，
            // 拿它们判定会把上一通的停止当成"当前会话麦克风断了"，去重连、烧掉只有 5 次的配额，
            // 甚至直接 RequestFinalize 把刚接起来的这一通掐死。
            if (!ReferenceEquals(track.Sink, _writeSession))
            {
                track.Alive = false;
                _logms.LogDetail($"{track.Label}的停止回调来自上一通的会话，本次会话不受影响" +
                    "（它的收尾由那一通自己负责）", _softwareName);
                return;
            }

            track.Alive = false;

            string reason = e.Exception != null
                ? $"异常: {AudioDeviceScanner.DescribeComError(e.Exception)}"
                : "端点正常结束";

            if (_stoppingByUser || !_isRecording || _finalized)
            {
                // 用户停止或会话已在收尾：麦克风那一路停止就是本次录音结束的信号，系统声音那几路交给它收尾
                if (e.Exception != null && track.Kind == TrackKind.Microphone)
                    _logms.LogError($"麦克风采集中异常停止: {reason}", _softwareName, e.Exception);

                if (track.Kind == TrackKind.Microphone) RequestFinalize();
                return;
            }

            if (track.Kind == TrackKind.Microphone)
            {
                _logms.LogError(
                    $"麦克风采集中断(录制端点疑似被重建/卸载，常见于蓝牙耳机多点回切)，准备重连: {reason} | " +
                    $"原端点={track.Label} ID={track.DeviceId} 现在状态={EndpointNow(track.DeviceId)}",
                    _softwareName, e.Exception);
                ScheduleMicrophoneRecovery();
                return;
            }

            _logms.LogWarning(
                $"{track.Label}采集中断(播放端点疑似被重建/卸载，常见于蓝牙耳机协议切换)，该路已摘除，其余音轨继续: {reason}",
                _softwareName);

            DetachTrack(track, closeWriter: true);
            ScheduleSystemRecovery(track);

            if (SystemSoundTrackCount == 0)
            {
                if (_microphoneOptional)
                    // 降级会话本来就只靠系统声音，但重连还排在后面，这里不能立刻判死
                    FinishDegradedSessionIfEmpty();
                else
                    _logms.LogWarning("所有系统声音采集已中断，本次录音只剩麦克风(本端)声音", _softwareName);
            }
        }

        // ------------------------------------------------------------------
        // 端点重建后的自动重连
        // ------------------------------------------------------------------

        /// <summary>
        /// 供 <see cref="RecordingService"/> 转发系统端点变化事件（已在后台设备线程上）。
        /// 这是"手机打完电话自动切回电脑"能不能续上的关键：切回来时系统不一定发默认设备变更，
        /// 更常见的是一串 移除 → 上线 → 状态变 Active；只认其中一种就会错过恢复时机，
        /// 现场表现就是"耳机已经回到电脑、微信也能打，助手却一直说找不到设备"。
        /// </summary>
        public void HandleEndpointChange(AudioEndpointChange change)
        {
            if (!_isRecording || _finalized || _stoppingByUser) return;

            switch (change.Kind)
            {
                case EndpointChangeKind.DefaultChanged:
                    HandleDefaultEndpointChanged(change);
                    break;
                case EndpointChangeKind.DeviceAdded:
                case EndpointChangeKind.DeviceStateChanged:
                    HandleDeviceAppeared(change);
                    break;
                case EndpointChangeKind.DeviceRemoved:
                    HandleDeviceRemoved(change);
                    break;
            }
        }

        /// <summary>默认设备变更：按"当前缺哪一路"补挂，而不是只看系统声音总路数是否为 0</summary>
        private void HandleDefaultEndpointChanged(AudioEndpointChange change)
        {
            if (change.Flow == DataFlow.Render)
            {
                // 启动宽限期内一律不处理：这一段的系统声音由 RecordingService 等完蓝牙协议切换后
                // 统一挂载；抢在这里开客户端正好抓住正在被拆掉的端点（0x80070490 的现场）。
                if (InStartupGrace()) return;
                EnsureMissingRenderRoles("默认播放端点变更");
                return;
            }

            if (change.Flow == DataFlow.Capture && !IsMicrophoneAlive && AllowAutoReconnect())
            {
                // 先派班、再催醒：顺序反了的话，新派的那班会把这次催醒信号复位掉，
                // 端点明明回来了却还要等满人工延迟。
                ScheduleMicrophoneRecovery();
                _micRecoverySignal.Set();
            }
        }

        /// <summary>
        /// 设备上线 / 状态变为 Active：这是"手机打完电话、耳机回到电脑"最可靠的信号之一。
        /// 只做"当前缺哪一路"的检查：蓝牙回切会连发一串事件，每条都去开设备
        /// 等于自己把端点重建搅乱。
        /// </summary>
        private void HandleDeviceAppeared(AudioEndpointChange change)
        {
            if (change.Kind == EndpointChangeKind.DeviceStateChanged && change.State != DeviceState.Active)
                return;
            if (!AllowAutoReconnect()) return;

            if (change.Flow == DataFlow.Capture)
            {
                if (IsMicrophoneAlive) return;
                _logms.LogDetail($"录制端点重新上线，安排接管麦克风: {change.DeviceName}", _softwareName);
                ScheduleMicrophoneRecovery();
                _micRecoverySignal.Set();
                return;
            }

            if (change.Flow == DataFlow.Render)
            {
                // 启动宽限期内交给录音服务的延时挂载，避免抢在协议切换中间
                if (InStartupGrace()) return;
                EnsureMissingRenderRoles($"播放端点重新上线: {change.DeviceName}");
            }
        }

        /// <summary>
        /// 设备移除：采集器自身的停止回调通常紧跟着来，正常路径由 OnTrackStopped 排恢复。
        /// 这里只处理"回调已经落地、轨已不活"的情况，避免在端点正被拆时又去开客户端；
        /// 排班本身有按角色的认领闸，和 OnTrackStopped 重复触发也不会挂出两条轨。
        /// </summary>
        private void HandleDeviceRemoved(AudioEndpointChange change)
        {
            if (!AllowAutoReconnect() || string.IsNullOrEmpty(change.DeviceId)) return;

            bool microphoneDead = false;
            var deadRoles = new List<(Role Role, string Label, string Suffix)>();
            lock (_lockObject)
            {
                foreach (var track in _tracks)
                {
                    if (track.DeviceId != change.DeviceId) continue;
                    // 轨还标着活：等它自己的停止回调来排恢复，这里提前开设备只会和系统抢端点
                    if (track.Alive) continue;
                    if (track.Kind == TrackKind.Microphone) microphoneDead = true;
                    else deadRoles.Add((track.Role, track.Label, track.RoleSuffix));
                }
            }

            if (microphoneDead)
            {
                ScheduleMicrophoneRecovery();
                _micRecoverySignal.Set();
            }

            foreach (var (role, label, suffix) in deadRoles)
            {
                if (!HasAliveTrack(TrackKind.SystemSound, role))
                    ScheduleSystemRoleRecovery(role, label, suffix);
            }
        }

        /// <summary>
        /// 当前这一通缺哪几路播放角色就补哪几路：Multimedia 必挂，
        /// Communications 与它不是同一设备时追加。以前只判断"系统声音总路数是否为 0"，
        /// 于是两个角色中途分成两台设备时，第二路永远补不上，通话里对方声音只剩一条静音轨。
        /// </summary>
        private void EnsureMissingRenderRoles(string reason)
        {
            if (_systemCaptureSkipped || !AllowAutoReconnect()) return;
            if (!_isRecording || _finalized || _stoppingByUser) return;

            foreach (var (role, label, roleSuffix) in BuildRenderCandidates())
            {
                if (HasAliveTrack(TrackKind.SystemSound, role)) continue;
                _logms.LogDetail($"{reason}：当前缺少{label}一路，安排补挂", _softwareName);
                ScheduleSystemRoleRecovery(role, label, roleSuffix);
            }
        }

        /// <summary>某类音轨里是否还有指定角色的活轨</summary>
        private bool HasAliveTrack(TrackKind kind, Role role)
        {
            lock (_lockObject)
            {
                return _tracks.Any(t => t.Alive && t.Kind == kind && t.Role == role);
            }
        }

        /// <summary>麦克风重连：延后一小会儿再动，给系统把端点重建完的时间；且整个会话有次数上限</summary>
        /// <summary>
        /// 会话刚起来这几秒内，系统声音那几路还没挂上（录音服务会故意等蓝牙协议切换，
        /// 而且解析端点本身要几百毫秒），麦克风也可能正好在启动那一瞬被通话软件抢走。
        /// 这时候"当前没有活着的音轨"不等于"这通电话录不了"，绝不能据此收尾——
        /// 一开就没了，正是用户反馈里最难查的那一种。
        /// </summary>
        private bool InStartupGrace()
        {
            if (_recordingStartTime == default) return false;
            int minGraceMs = GetIntSetting("启动宽限最小毫秒", 3000);
            int graceMs = Math.Max(minGraceMs, GetIntSetting("蓝牙端点切换等待毫秒", 1200) + 2000);
            return (DateTime.Now - _recordingStartTime).TotalMilliseconds < graceMs;
        }

        /// <summary>宽限期内不做生死判断，但一定要在宽限期后再回来看一次，避免挂着不收尾</summary>
        private void RecheckRecoverySoon()
        {
            int armed = _sessionCount;
            _ = Task.Delay(1000).ContinueWith(_ =>
            {
                if (!SameSessionAs(armed)) return;
                if (_isRecording && !_finalized && !_stoppingByUser) ScheduleMicrophoneRecovery();
            }, TaskScheduler.Default);
        }

        private void ScheduleMicrophoneRecovery()
        {
            int max = MaxRecoverAttempts();
            bool patient = _microphoneRecoverAttempts >= max;

            if (!AllowAutoReconnect())
            {
                // 关了重连不等于"这通电话不用录了"：对方声音那几路还在正常录，
                // 只有确实一个音源都不剩时才收尾。
                if (SystemSoundTrackCount == 0)
                {
                    if (InStartupGrace())
                    {
                        // 开局这几秒判不了生死，但也不能永远挂着：宽限期过后再回来看一次
                        RecheckRecoverySoon();
                        return;
                    }
                    _logms.LogWarning("麦克风不可用且已关闭自动重连，本次录音到此结束", _softwareName);
                    RequestFinalize();
                    return;
                }
                _logms.LogWarning("麦克风不可用；已关闭自动重连，本次继续只录对方声音", _softwareName);
                return;
            }

            if (patient && SystemSoundTrackCount == 0)
            {
                if (InStartupGrace())
                {
                    // 宽限期内不收尾，但探针要继续排班：等期满还没有别的音源，由下面那次失败判死
                    _logms.LogDetail("麦克风暂不可用，系统声音还在挂载中，本次不收尾，继续排探针", _softwareName);
                }
                else
                {
                    _logms.LogError(
                        $"麦克风重连已达上限({max}次)且没有其它音源，本次录音到此结束，已录到的内容照常保存",
                        _softwareName);
                    RequestFinalize();
                    return;
                }
            }

            // 配额用尽后不再"判死整段录音"：快试阶段结束，改成长间隔静默探针，
            // 真正的恢复仍然由默认设备变更事件推进。对方声音比本端声音要紧，
            // 不能因为麦克风没回来就把整通电话的录音提前收尾。
            if (patient && !_micPatientNoticeLogged)
            {
                _micPatientNoticeLogged = true;
                _logms.LogWarning(
                    $"麦克风重连已用尽快试配额({max}次)，改为长间隔静默重试；对方声音照常录制，" +
                    "麦克风回来时会自动接上", _softwareName);
            }

            // 认领"这一通的重连名额"必须是一次动作：调用方来自三个不同的线程
            // （麦克风自己的停止回调、系统端点变化监听、宽限期后的复查），
            // 蓝牙协议切换那一刻它们几乎是同时到的。查一眼再置位会让两三班重连同时开跑，
            // 每班都可能各自建一段麦克风采集器（同一台采集端点上多个客户端是并发的，实测过），
            // 结果就是重复音轨、音量叠加、还顺手烧掉只有 5 次的重连配额。
            // 和系统声音那个挂载闸用同一套做法：锁只保护这个标志位，设备工作照旧在锁外。
            lock (_lockObject)
            {
                if (_recoverInFlight) return;
                _recoverInFlight = true;
            }

            int delayMs = MicrophoneRecoveryDelayMs(_microphoneRecoverAttempts);
            int armedSession = _sessionCount;
            // 信号在派班这一侧复位（不是在探针线程里复位），否则"事件先到、线程后复位"
            // 会把这次催醒吃掉，端点明明回来了却还要等满延迟。
            _micRecoverySignal.Reset();
            _logms.LogDetail($"下一次麦克风重连将在 {delayMs}ms 后尝试", _softwareName);
            _ = Task.Run(() =>
            {
                // 不是死等 delayMs：期间一旦系统报"默认录制端点变了"，这一班立刻提前执行。
                _micRecoverySignal.Wait(delayMs);
                if (!SameSessionAs(armedSession)) { return; }
                if (_finalized || _stoppingByUser || !_isRecording) { ReleaseRecoverClaim(armedSession); return; }
                try
                {
                    RunDeviceWork(() =>
                    {
                        bool retryLater = false;
                        try
                        {
                            if (!SameSessionAs(armedSession)) return;
                            if (_finalized || _stoppingByUser || !_isRecording) return;
                            if (IsMicrophoneAlive) return;

                            // 故意不在锁内等待端点：WaitForDefault 最长要阻塞到超时，
                            // 抱着锁等会把界面和停止流程一起卡住。
                            lock (_lockObject)
                            {
                                _microphoneRecoverAttempts++;
                            }

                            _logms.LogMessage(
                                patient
                                    ? $"静默探针：再试一次接管麦克风(累计第{_microphoneRecoverAttempts}次)"
                                    : $"正在重连麦克风采集(第{_microphoneRecoverAttempts}次)…",
                                _softwareName);

                            // 快试配额用尽后只做一次即时探测，不再抱着端点等两秒半：
                            // 反复激活免提端点会加重蓝牙抖动，那正是"助手一开电话就坏"的来源之一。
                            if (OpenMicrophoneTrack(out string error, waitForDevice: !patient))
                            {
                                _logms.LogMessage("麦克风采集已重连，录音继续", _softwareName);
                            }
                            else
                            {
                                _logms.LogWarning($"麦克风重连失败: {error}", _softwareName);
                                if (!IsMicrophoneAlive && SystemSoundTrackCount == 0 && !InStartupGrace())
                                    RequestFinalize();
                                else if (!IsMicrophoneAlive && _isRecording) retryLater = true;
                            }
                        }
                        finally
                        {
                            ReleaseRecoverClaim(armedSession);

                            // 下一班必须在本次工作真正结束后再排：调度是异步投递的，
                            // 排在投递之后读到的永远是"还没试"，那样慢速重试根本不会续上。
                            if (retryLater && _isRecording && !_finalized && !_stoppingByUser)
                                ScheduleMicrophoneRecovery();
                        }
                    });
                }
                catch (Exception ex)
                {
                    ReleaseRecoverClaim(armedSession);
                    _logms.LogWarning($"麦克风重连调度异常: {ex.Message}", _softwareName);
                    if (!IsMicrophoneAlive && SystemSoundTrackCount == 0 && !InStartupGrace()) RequestFinalize();
                }
            });
        }

        /// <summary>
        /// 归还"这一通的重连名额"，只认自己那一通。上一通的探针是在等满延迟之后才醒的，
        /// 无条件清标志会把新一通刚刚认领的名额一起清掉：于是两道重连同时开跑，
        /// 各自建一段麦克风采集（同一台采集端点上多个客户端是并发的，实测过），
        /// 结果就是重复音轨、音量叠加、还顺手烧掉只有几次的重连配额。
        /// 会话真的结束时不清也没关系：下一通 PrepareSession 会把这个标志一并复位。
        /// </summary>
        private void ReleaseRecoverClaim(int armedSession)
        {
            if (!SameSessionAs(armedSession)) return;
            _recoverInFlight = false;
        }

        /// <summary>系统声音某一路死掉后重挂（对方声音比本端声音更要紧，不能一掉就没了）</summary>
        private void ScheduleSystemRecovery(CaptureTrack dead)
        {
            ScheduleSystemRoleRecovery(dead.Role, dead.Label, dead.RoleSuffix);
        }

        /// <summary>
        /// 按播放角色排一班系统声音补挂。三道闸，缺一不可：
        /// 1. 同一角色同一会话只允许一班在跑——停止回调与端点事件几乎同时到达，
        ///    两班各自 AttachOneTrack 会把同一路声音录两遍（成品音量翻倍）；
        /// 2. 到点后重新解析该角色的默认端点，已经被活的轨覆盖就什么都不做；
        /// 3. 开关、仅麦克风策略、配额、会话号统一在这里判断，调用方不必各自重复。
        /// </summary>
        private void ScheduleSystemRoleRecovery(Role role, string label, string roleSuffix)
        {
            if (!AllowAutoReconnect() || _systemCaptureSkipped) return;

            int max = MaxRecoverAttempts();
            if (_systemRecoverAttempts >= max) return;

            int armedSession = _sessionCount;
            lock (_lockObject)
            {
                // 认领必须是"查一眼再置位"的原子动作，否则同一角色会同时排两班
                if (!_systemRecoveryScheduled.Add((armedSession, role))) return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ReconnectDelayMs());
                    RunDeviceWork(() =>
                    {
                        try
                        {
                            if (!SameSessionAs(armedSession)) return;
                            if (_finalized || _stoppingByUser || !_isRecording) return;
                            if (_systemCaptureSkipped) return;

                            // 先看系统现在把这个角色指到了哪个端点：已经挂上了就别再挂一条重复的
                            string? nowDeviceId = CurrentDeviceId(DataFlow.Render, role);
                            bool alreadyCovered;
                            lock (_lockObject)
                            {
                                alreadyCovered = _tracks.Any(t =>
                                    t.Alive && t.Kind == TrackKind.SystemSound &&
                                    t.Role == role && t.DeviceId == nowDeviceId);
                                // 已经被活的轨覆盖就不算一次重连：否则一串端点事件
                                // 会把只有 5 次的配额在"什么都没做"的情况下烧光。
                                if (!alreadyCovered) _systemRecoverAttempts++;
                            }

                            if (alreadyCovered) return;

                            _logms.LogDetail($"尝试重新挂载{label}采集", _softwareName);
                            AttachOneTrack(role, label, roleSuffix);
                            if (IsCapturingSystemSound)
                                _logms.LogMessage($"{label}采集已重连，录音继续", _softwareName);
                            else
                                FinishDegradedSessionIfEmpty();
                        }
                        finally
                        {
                            // 只销自己这一班（会话号+角色）的账，不能顺手清掉新会话刚认领的名额
                            lock (_lockObject) _systemRecoveryScheduled.Remove((armedSession, role));
                        }
                    });
                }
                catch (Exception ex)
                {
                    lock (_lockObject) _systemRecoveryScheduled.Remove((armedSession, role));
                    _logms.LogWarning($"{label}重连调度异常: {ex.Message}", _softwareName);
                }
            });
        }

        /// <summary>
        /// 降级会话（没有麦克风）唯一的音源就是系统声音：只有当"确实没有活的轨"且
        /// "重连次数用尽/已关闭重连"时才能判死，否则一断线就把整段录音提前收尾。
        /// </summary>
        private void FinishDegradedSessionIfEmpty()
        {
            // 麦克风已经恢复时这次会话就不再是降级会话：哪怕标志因旧路径没复位，
            // 也绝不能因为系统声音那几路全掉了就把仍在录的麦克风会话收尾。
            if (!_microphoneOptional || IsMicrophoneAlive) return;
            if (IsCapturingSystemSound) return;
            if (InStartupGrace())
            {
                // 宽限期内判不了生死（系统声音可能正在挂、麦克风可能正在被通话软件抢）。
                // 但也不能因此永远挂着不收尾：宽限期内每秒复查一次，期满仍没有音源就判死。
                int armedSession = _sessionCount;
                _ = Task.Delay(1000).ContinueWith(_ =>
                {
                    if (!SameSessionAs(armedSession)) return;
                    if (_isRecording && !_finalized && !_stoppingByUser) FinishDegradedSessionIfEmpty();
                }, TaskScheduler.Default);
                return;
            }
            // 还有重连排在队上时不判死，等那一次的结果
            if (AllowAutoReconnect() && _systemRecoverAttempts < MaxRecoverAttempts()) return;

            _logms.LogError("降级会话的所有音源都已中断且重试用尽，本次录音到此结束", _softwareName);
            RequestFinalize();
        }

        /// <summary>该端点现在还在不在（判定交给扫描器，那里区分"已销毁/不可用/可用"）</summary>
        private static string EndpointNow(string? deviceId) => AudioDeviceScanner.ClassifyEndpoint(deviceId);

        private static string? CurrentDeviceId(DataFlow flow, Role role)
        {
            try
            {
                using var device = AudioDeviceScanner.OpenDefault(flow, role);
                return device?.ID;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 把设备相关工作交给宿主注入的后台调度器。实测（2026-10-15）：采集器在 MTA 线程池线程上
        /// 创建、启动、收数据都正常，"必须在 STA/UI 线程上建采集器"不成立；反过来，把这些活儿
        /// 投递到界面线程会让一次麦克风重连把界面卡住 210ms（端点正在重建时最长可到 DeviceWaitMs）。
        /// </summary>
        private void RunDeviceWork(Action action)
        {
            var marshaler = _deviceWorkMarshaler;
            if (marshaler != null)
            {
                marshaler(action);
                return;
            }

            // 宿主没注入调度器时（例如自检控制台宿主）另起一条后台线程，同样不碰界面线程
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    _logms.LogWarning($"后台恢复任务异常: {ex.Message}", _softwareName);
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        // ------------------------------------------------------------------
        // 停止与收尾
        // ------------------------------------------------------------------

        public void StopRecording()
        {
            // 先记下"有一次挂断压在这次建立上"，再走下面的分支。
            // 只在看 _finalized 那一支里记是不够的：实测挂断也可能落在"上一通还没收尾完、
            // 这一通已经在 PrepareSession 里"的那一侧 —— 那时 _stoppingByUser 会被 PrepareSession
            // 清成 false，BeginSession 照常开始，又变成没人能停的录音（3/3 稳定复现）。
            if (Volatile.Read(ref _startPending) > 0) _stopArrivedDuringStart = true;

            lock (_lockObject)
            {
                if (_finalized)
                {
                    // 上一通已经收尾、这一通正卡在"登记会话+开采集设备"那几秒里 —— 这是挂断最容易撞上
                    // 的时刻（上一通还占着设备时，这次开头要先等它放开）。以前这里直接 return，
                    // 挂断就这么被吃掉了：随后的 PrepareSession 会把 _stoppingByUser 清成 false，
                    // BeginSession 照常开始，留下一通没人能停的录音（实测挂断落在这一段时 3/3 稳定：
                    // 会话还在录，一路采集器和一个 .tmp.wav 一直留到进程退出 —— 麦克风被本进程占死，
                    // ✕ 只是隐藏到托盘，所以"关掉重开也不解决"里也有这一份）。
                    if (Volatile.Read(ref _startPending) > 0 && !_stoppingByUser)
                    {
                        _stoppingByUser = true;
                        _stopArrivedDuringStart = true;
                        _logms.LogDetail("上一通已收尾、这一通还在建立，先把这通标记为已结束；它开完设备后立刻回收，不留没人能停的录音",
                            _softwareName);
                    }
                    return;
                }
                // 同一个通话窗口往往会连着发来 HIDE + DESTROY 两个结束事件，
                // 停一次就够：重复停会重复武装看门狗，日志里也会出现两条"已请求停止"。
                if (_stoppingByUser) return;

                _stoppingByUser = true;
                try
                {
                    // 与启动顺序相反：先摘系统声音再停麦克风，降低两端同时重建时蓝牙链路抖动的概率
                    foreach (var track in _tracks)
                    {
                        if (!track.Alive || track.Kind != TrackKind.SystemSound) continue;
                        try
                        {
                            track.Capture?.StopRecording();
                        }
                        catch (Exception ex)
                        {
                            _logms.LogWarning($"停止{track.Label}采集时异常: {ex.Message}", _softwareName);
                        }
                    }

                    var microphone = _tracks.LastOrDefault(t => t.Alive && t.Kind == TrackKind.Microphone);
                    if (microphone?.Capture != null)
                    {
                        microphone.Capture.StopRecording();
                        _logms.LogDetail("麦克风采集中已请求停止", _softwareName);
                        // 正常收尾由 OnTrackStopped 触发；再加一个看门狗，
                        // 防止设备异常时停止事件不回来导致会话永久卡在"录音中"。
                        // 必须认准本次会话：新会话会把 _finalized 重置成 false，
                        // 只判 _finalized 的话，上一次会话留下的这个 5 秒看门狗会把正在录的下一次会话中途掐死
                        // （实测：紧接一次"立即停止"的会话只录到一半就被收尾，成品明显偏小）。
                        int stoppingSession = _sessionCount;
                        // 看门狗时长可配置：设备异常时"停止事件多久不回来该强制收尾"因机器差异很大
                        int stopWatchdogMs = Math.Max(500, GetIntSetting("停止看门狗超时毫秒", 5000));
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(stopWatchdogMs);
                            if (_finalized || !_stoppingByUser || !SameSessionAs(stoppingSession)) return;
                            _logms.LogWarning("停止事件超时未返回，强制结束本次录音会话", _softwareName);
                            RequestFinalize();
                        });
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logms.LogError($"停止录音时发生异常: {ex.Message}", _softwareName, ex);
                }
            }

            // 麦克风流不存在（例如从未启动）时不会有停止事件回来，直接收尾
            RequestFinalize();
        }

        private void RequestFinalize()
        {
            // 正在排队等探针的线程不用再等满延迟，立刻醒来发现自己该收工
            _micRecoverySignal.Set();

            int durationSeconds;
            int attachedTracks;
            string mixedPath;
            WriteSession? ws;
            List<CaptureTrack> session;
            bool sessionWasLive;
            lock (_lockObject)
            {
                if (_finalizeStarted) return;
                _finalizeStarted = true;
                _finalized = true;
                // 这一刻这通电话到底"开始"过没有。挂断落在采集设备还没开好的那几秒里时，
                // 麦克风可能已经采到几百毫秒声音，但这根本不是一通通话：
                // 以前照样混出一个几十 KB 的 mp3 躺在录音目录里，用户看到的就是"莫名其妙多一个文件"。
                sessionWasLive = _isRecording;
                _isRecording = false;
                GlobalsVariables.是否正在录音 = false;
                _isPaused = false;
                // 会话从未真正开始过（启动就失败）时相减会得到负数并溢出成 int.MinValue
                attachedTracks = _tracks.Count(t => t.Kind == TrackKind.SystemSound && (t.Alive || t.BytesQueued > 0));
                durationSeconds = _recordingStartTime == default
                    ? 0
                    : (int)Math.Round(Math.Max(0, (DateTime.Now - _recordingStartTime).TotalSeconds));
                _recordingStartTime = default;
                // 混音输出文件名也一起定格：它是字段，下一通的 PrepareSession 会把它改成自己的名字。
                // 收尾如果到时候再读字段，这一通的声音就写进了下一通的文件里 ——
                // 日志还会指着下一通的文件名说"录音文件已保存"，两通内容互相覆盖，文件名和通话对不上。
                mixedPath = _outputMixedFileName;
                // 写入组件同样在这一刻定格：释放+混音要在后台跑几百毫秒到几秒，
                // 期间下一通的 PrepareSession 已经把 _writeSession 换成它自己那一份了。
                // 收尾如果到时候再读字段，一句 Cancel 停掉的就是下一通正在录音的落盘线程。
                ws = _writeSession;
                // 整个收尾只认这一份快照。释放要跑几百毫秒甚至几秒（每路都有超时上限），
                // 期间新会话完全可能已经开始并把它的音轨塞进 _tracks —— 收尾如果到时候再看 _tracks，
                // 就会拿新会话的临时轨去混音、混完还把它们删掉（本次录音变成别人的，别人那通又被判空）。
                session = ClaimTracksForCleanupLocked();
            }

            // 释放采集器会 Join 采集线程，必须在别的线程上做
            Task.Run(() =>
            {
                try
                {
                    CloseWriteSession(ws);

                    lock (_lockObject)
                    {
                        DisposeWriters(session, "临时轨");
                    }

                    DisposeSourcesOnWorker(session).ContinueWith(_ =>
                    {
                        try
                        {
                            ProduceFinalFiles(durationSeconds, attachedTracks, session, mixedPath, sessionWasLive);
                        }
                        catch (Exception ex)
                        {
                            _logms.LogError($"生成最终录音文件时发生异常: {ex.Message}", _softwareName, ex);
                            DeleteTempTracks(session);
                        }
                        finally
                        {
                            RecordingStopped?.Invoke(this, EventArgs.Empty);
                        }
                    });
                }
                catch (Exception ex)
                {
                    _logms.LogError($"收尾录音资源时发生异常: {ex.Message}", _softwareName, ex);
                    RecordingStopped?.Invoke(this, EventArgs.Empty);
                }
            });
        }

        /// <summary>
        /// 锁内认领"还没人善后"的音轨，返回一份快照。收尾与残留回收都靠它划分归属：
        /// 查标志和置标志在同一次持锁里完成，所以同一条轨不可能被两拨人各善后一次、
        /// 也不可能出现两拨人都以为对方会管而谁都不管。
        /// </summary>
        private List<CaptureTrack> ClaimTracksForCleanupLocked()
        {
            var session = new List<CaptureTrack>();
            foreach (var track in _tracks)
            {
                if (track.CleanupClaimed) continue;
                track.CleanupClaimed = true;
                session.Add(track);
            }

            // 认领就等于"这批设备句柄归我放、还没放"：挂账挂在这里，因为所有收尾/回收路径
            // 都只能从这一个漏斗拿到音轨，不会有第二条路悄悄漏掉计数。
            if (session.Count > 0) Interlocked.Add(ref _releasesInFlight, session.Count);

            return session;
        }

        private List<CaptureTrack> ClaimTracksForCleanup()
        {
            lock (_lockObject)
            {
                return ClaimTracksForCleanupLocked();
            }
        }

        /// <summary>
        /// 在独立线程上释放快照里的采集器与端点对象（Dispose 内部会 Join 采集线程）。
        /// 每一路单独限时、单独捕获异常：NAudio 的 WasapiCapture.Dispose() 里没有 try/finally，
        /// 而它是 StopRecording() → captureThread.Join()（无超时）→ audioClient.Dispose() 这个顺序，
        /// 端点正在被系统拆掉时那条采集线程可能迟迟不退出，Dispose 就一去不回。
        /// 实测过一次这种卡死：整个释放循环停在第一路，后面的音轨不再释放、最终文件不再生成
        /// （目录里只剩 .mic1.tmp.wav 这些临时轨）、RecordingStopped 也不再发出（托盘一直闪），
        /// 麦克风那个客户端被一个永不释放的对象占着 —— 而 ✕ 只是隐藏到托盘，
        /// 这个状态会跟着原进程一直留到真正退出，看起来就是"关掉重开也不解决"。
        /// </summary>
        private Task DisposeSourcesOnWorker(List<CaptureTrack> session)
        {
            return Task.Run(() =>
            {
                try
                {
                    LastReleaseReport = ReleaseTracks(session, "收尾");
                }
                finally
                {
                    CountReleaseFinished(session);
                }
            });
        }

        /// <summary>
        /// 释放完成销账。写在 finally 里：哪怕某一路抛异常，账也必须平，
        /// 不然计数器只涨不落，之后每一通电话启动都会白等满预算。
        /// </summary>
        private void CountReleaseFinished(List<CaptureTrack> session)
        {
            if (session.Count > 0) Interlocked.Add(ref _releasesInFlight, -session.Count);
        }

        /// <summary>收尾时每一路音轨的释放结果，用于日志与自检（哪一路没放开、花了多久）</summary>
        public string LastReleaseReport { get; private set; } = "";

        /// <summary>逐路有界释放，返回一行结果给日志与自检用。</summary>
        private string ReleaseTracks(List<CaptureTrack> session, string tag)
        {
            var sources = new List<(CaptureTrack track, WasapiCapture? capture, MMDevice? device)>();

            lock (_lockObject)
            {
                foreach (var track in session)
                {
                    sources.Add((track, track.Capture, track.Device));
                    track.Capture = null;
                    track.Device = null;
                    // 交给释放之后这条轨就不再是"活着"的了：留着 Alive=true 会让界面、
                    // 重连判断和无数据自检都以为这一路还在采，实际采集对象已经放掉了
                    track.Alive = false;
                }
            }

            var parts = new List<string>();
            int budgetMs = GetIntSetting("收尾释放总预算毫秒", 8000);
            long startedAt = Environment.TickCount64;

            foreach (var (track, capture, device) in sources)
            {
                if (capture == null && device == null) continue;

                string name = string.IsNullOrEmpty(track?.Label) ? "未命名音轨" : track!.Label;
                int remaining = (int)Math.Max(0, budgetMs - (Environment.TickCount64 - startedAt));
                try
                {
                    parts.Add($"{name}={ReleaseOne(name, capture, device, remaining)}");
                }
                catch (Exception ex)
                {
                    // 单路的任何意外都不许影响别的音轨，也不许让收尾走不下去
                    parts.Add($"{name}=异常({ex.GetType().Name})");
                    _logms.LogError($"释放{name}采集器时发生未预期异常: {ex.Message}", _softwareName, ex);
                }
            }

            string report = string.Join(" | ", parts);
            bool incomplete = parts.Exists(p =>
                p.Contains("超时") || p.Contains("异常") || p.Contains("未等待") || p.Contains("失败"));
            if (incomplete)
            {
                _logms.LogWarning($"{tag}释放未全部完成: {report}", _softwareName);
                RaiseEndpointMayBeHeld(tag, report);
            }
            else if (parts.Count > 0)
                _logms.LogDetail($"{tag}释放: {report}", _softwareName);

            return report;
        }

        /// <summary>
        /// 有一路采集器没在预算时间内放开端点。对用户来说这不是"录音失败"（成品已经落盘了），
        /// 而是下一步会碰到的事：免提(Hands-Free)通道还被本进程认着的时候，
        /// 系统不会把耳机切回高音质立体声(A2DP)，于是"电话打完了但电脑音乐不回耳机/只有单声道/音量很小"。
        /// 一定要当场说出来，否则用户只会觉得"助手和蓝牙耳机冲突"，而且不知道要等多久才好。
        /// </summary>
        private void RaiseEndpointMayBeHeld(string tag, string report)
        {
            if (EndpointMayBeHeld == null) return;

            // 把"此刻这路端点上都有谁的音频会话"一起说给用户：这是他们能自己处理的唯一一部分
            // （看到微信/QQ 的进程还挂在上面 → 等它放或把耳机断开重连；什么都没看到 → 是系统没把
            // 端点还回来，得去声音设置里重选）。诊断读不到绝不能把提示本身弄没。
            string who = "";
            try
            {
                who = " 现在这路端点上的音频会话：播放=" + AudioDeviceScanner.EndpointSessions(DataFlow.Render)
                    + " 录制=" + AudioDeviceScanner.EndpointSessions(DataFlow.Capture)
                    + "。如果里面是通话软件占着，一般是它还没放，稍等或把耳机断开重连一次；"
                    + "如果什么都没看到，说明系统还没把耳机还给电脑，需要在声音设置里重选一次默认设备。";
            }
            catch { }

            string hint =
                "这通电话录完之后，助手有一路采集设备没有立刻放开（" + tag + "：" + report + "）。"
                + "这通常出现在蓝牙耳机在免提和立体声之间来回切换的时候：端点被系统拆掉重建，释放就要等它几秒。"
                + "在这期间电脑声音可能暂时回不到耳机的高音质通道。助手不会一直占着它——"
                + "稍等几秒到几十秒一般会自动恢复；如果耳机迟迟不回电脑，把耳机断开重连一次即可。"
                + who;
            try
            {
                EndpointMayBeHeld?.Invoke(this, hint);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"端点占用提示发送失败: {ex.Message}", _softwareName);
            }
        }

        /// <summary>
        /// 释放一路采集。真正的保护是那个有超时的等待：NAudio 的 Dispose 里 Join 没有超时，
        /// 我们把它整个关进 Task.Run 里等，等不到就放弃等待继续收尾（文件照样落地），
        /// 被放弃的那一路稍后自己 release 成功时由 ObserveLateFailure 补一行日志。
        /// （这里曾经还加过"先等该轨报停止"的一步，实测反而让健康的收尾从 115ms 变成 2858ms，
        /// 并在边界情况下打出误导性的"停止回调未返回"，已删：保护作用完全来自下面这个超时等待。）
        /// </summary>
        private string ReleaseOne(string name, WasapiCapture? capture, MMDevice? device, int budgetMs)
        {
            var notes = new List<string>();

            if (capture != null)
            {
                long began = Environment.TickCount64;
                var releasing = Task.Run(capture.Dispose);
                int disposeWaitMs = Math.Max(0, Math.Min(GetIntSetting("单路释放超时毫秒", 3000), budgetMs));
                if (disposeWaitMs <= 0)
                {
                    notes.Add("未等待(收尾预算用尽)");
                    ObserveLateFailure(releasing, name);
                }
                else if (!releasing.Wait(disposeWaitMs))
                {
                    notes.Add($"释放超时({disposeWaitMs}ms,这一路端点可能暂时仍被本进程占用)");
                    ObserveLateFailure(releasing, name);
                }
                else
                {
                    notes.Add($"已释放({Environment.TickCount64 - began}ms)");
                }
            }

            if (device != null)
            {
                try
                {
                    device.Dispose();
                }
                catch (Exception ex)
                {
                    // 端点对象的释放失败不能连带影响别人，但它也得留下痕迹
                    notes.Add($"端点对象释放失败({ex.GetType().Name})");
                    _logms.LogWarning($"释放{name}的端点对象失败: {ex.Message}", _softwareName);
                }
            }

            return string.Join(",", notes);
        }

        /// <summary>被放弃的释放任务后来成败都要留痕，不能变成静默的未观察异常</summary>
        private void ObserveLateFailure(Task releasing, string name)
        {
            _ = releasing.ContinueWith(t =>
            {
                if (t.Exception != null)
                    _logms.LogWarning($"迟到的{name}采集器释放最终失败: {t.Exception.GetBaseException().Message}",
                        _softwareName);
                else
                    _logms.LogDetail($"{name}采集器在超时之后完成了释放", _softwareName);
            }, TaskScheduler.Default);
        }

        /// <summary>停掉并等待"这一通"的写入线程落盘退场。传的是收尾那一刻定格的会话级组件，不是当前字段。</summary>
        private void ShutdownWriteLoop(WriteSession? ws, int timeoutMs = -1)
        {
            if (ws == null) return;
            if (timeoutMs <= 0) timeoutMs = Math.Max(500, GetIntSetting("写入线程退场等待毫秒", 5000));
            try
            {
                if (!ws.Cts.IsCancellationRequested) ws.Cts.Cancel();
                if (!ws.Finished.Wait(timeoutMs))
                    _logms.LogWarning($"写入线程 {timeoutMs}ms 内没有退场，本次会话的临时文件可能还没写完（磁盘或文件被占用）",
                        _softwareName);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"停止写入线程时发生异常: {ex.Message}", _softwareName);
            }
        }

        /// <summary>停一份写入组件并把它从"还开着"的名单里摘掉（幂等：收尾和残留回收可能都来停同一个）</summary>
        private void CloseWriteSession(WriteSession? ws, int timeoutMs = -1)
        {
            if (ws == null) return;
            lock (_openWriteSessions)
            {
                _openWriteSessions.Remove(ws);
            }

            ShutdownWriteLoop(ws, timeoutMs);
        }

        /// <summary>
        /// 回收没人停掉的写入线程。只可能在"当前没有会话在录"时走到（PrepareSession 开头就被
        /// _isRecording 挡住了），所以名单里剩下的都是孤儿：比如会话一条轨都没建起来就失败了，
        /// 它的 Sink 没人拿得到，线程和队列会一直挂到进程退出。
        /// </summary>
        private void CloseAllOpenWriteSessions()
        {
            WriteSession[] orphans;
            lock (_openWriteSessions)
            {
                orphans = _openWriteSessions.ToArray();
                _openWriteSessions.Clear();
            }

            if (orphans.Length == 0) return;
            _logms.LogWarning($"上一通留下 {orphans.Length} 个没人停掉的写入线程，先收干净再开始新一通", _softwareName);
            int orphanWaitMs = Math.Max(200, GetIntSetting("残留写入线程等待毫秒", 2000));
            foreach (var ws in orphans) ShutdownWriteLoop(ws, orphanWaitMs);
        }

        private void DisposeWriters(List<CaptureTrack> session, string what)
        {
            foreach (var track in session)
            {
                DisposeSafe(track.Writer, track.Label + what);
                track.Writer = null;
            }
        }

        private void DisposeSafe(WaveFileWriter? writer, string what)
        {
            try
            {
                writer?.Dispose();
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"关闭{what}失败: {ex.Message}", _softwareName);
            }
        }

        /// <summary>摘除一路采集：标记为不活跃并关闭它的写入器，已写到的临时文件保留给收尾混音使用</summary>
        private void DetachTrack(CaptureTrack track, bool closeWriter)
        {
            track.Alive = false;
            if (!closeWriter) return;

            DisposeSafe(track.Writer, track.Label + "临时轨");
            track.Writer = null;
        }

        /// <summary>
        /// 麦克风这一路"开设备时抛异常"之后的完整退场。以前只做了 DetachTrack：
        /// 这条死轨一直留在 _tracks 里，它握着的 MMDevice/采集器句柄要等进程退出才放——
        /// 而那正是蓝牙端点正在重建、最需要有引用被放开的时候；同时 _microphoneSegments 已经被
        /// 这一次尝试加过 1，下一次重试就变成"第 2 段"，成品文件名和段号都对不上真实内容。
        /// 现在把实例从表里摘掉、段号退回去、0 字节的临时文件删掉、设备与半截采集器放开，
        /// 这样上面的重试循环才可能真的干净地再开一次。
        /// </summary>
        private void UnwindFailedMicrophoneAttempt(CaptureTrack track)
        {
            // 归属判据：这一刻这条失败轨到底还归谁管。
            // 收尾(RequestFinalize)是在同一把锁里把 _tracks 快照走再释放的；如果它已经开工，
            // 这条轨（连同它的临时文件）就在它手里，我这里再摘表、再删文件，它读到的就是被删掉的文件
            // ——同一形状的错我在系统声音那一路真的犯过一次（S13：整通不出成品，已回退）。
            // 所以只有"还没开工"时才由我退场；否则一概不动，交给收尾那侧清理。
            bool ownedByMe;
            lock (_lockObject)
            {
                ownedByMe = !_finalizeStarted && !_finalized;
                if (ownedByMe)
                {
                    for (int i = _tracks.Count - 1; i >= 0; i--)
                    {
                        if (!ReferenceEquals(_tracks[i], track)) continue;
                        _tracks.RemoveAt(i);
                        break;
                    }

                    if (track.Segment == _microphoneSegments && _microphoneSegments > 0) _microphoneSegments--;
                }
            }

            if (!ownedByMe)
            {
                Interlocked.Increment(ref _failedAttemptsHandedToFinalize);
                _logms.LogWarning(
                    "这一次失败的麦克风挂载已交给收尾那侧清理（不摘表、不删它的临时轨，避免收尾读到被删掉的文件）",
                    _softwareName);
                return;
            }

            // 释放必须有界：NAudio 的 Dispose 会 Join 采集线程，端点正在重建时可能一去不回。
            // 以前这里是同步 StopRecording + Dispose，一旦卡住，StartMicrophoneCore 的 finally 永远不执行，
            // _sessionBeginInFlight 会一直为 true，本次进程后续所有录音都会被
            // "已有另一个启动请求正在建立录音会话" 挡掉，只能重启进程。
            try
            {
                int releaseBudget = Math.Max(500, GetIntSetting("单路释放超时毫秒", 3000));
                string releaseReport = ReleaseOne(track.Label + "(失败尝试)", track.Capture, track.Device, releaseBudget);
                _logms.LogDetail($"失败的麦克风挂载退场释放: {releaseReport}", _softwareName);
            }
            catch (Exception ex)
            {
                // ReleaseOne 自己已经逐段兜底；走到这里只可能是记账/日志异常，仍然不能影响后续重试
                _logms.LogWarning($"回收失败的麦克风采集器时异常(继续): {ex.Message}", _softwareName);
            }

            track.Capture = null;
            track.Device = null;

            try
            {
                // 只删这一次尝试留下的空临时文件：真有字节说明它其实采到过东西，留给收尾去处理
                if (!string.IsNullOrWhiteSpace(track.TempPath) && File.Exists(track.TempPath)
                    && new FileInfo(track.TempPath).Length == 0)
                {
                    File.Delete(track.TempPath);
                }
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"清理失败尝试的临时轨(不影响录音): {ex.Message}", _softwareName);
            }
        }

        public void PauseRecording()
        {
            lock (_lockObject)
            {
                if (!_isRecording || _isPaused) return;
                _isPaused = true;
                // 这里绝不能把 GlobalsVariables.是否正在录音 清成 false：
                // 全局热键的"结束录音"那一支（默认 Ctrl+End）就是拿它当条件的（GlobalHotkey.cs:131），
                // 一清就等于用户在暂停期间按什么都没有反应 —— 暂停中恰恰是最想按停的时刻。
                // 这个标志的语义只有一个读者，就是"有一通录音还开着（含暂停）"。
                _logms.LogMessage("录音已暂停", _softwareName);
            }
        }

        public void ResumeRecording()
        {
            lock (_lockObject)
            {
                if (!_isRecording || !_isPaused) return;
                _isPaused = false;
                _logms.LogMessage("录音已恢复,正在继续录音", _softwareName);
            }
        }

        public bool IsRecording()
        {
            lock (_lockObject)
            {
                return _isRecording;
            }
        }

        public bool IsPaused()
        {
            lock (_lockObject)
            {
                return _isPaused;
            }
        }

        // ------------------------------------------------------------------
        // 最终文件生成：统一混音 + 按用户选择的格式转码
        // ------------------------------------------------------------------

        private void ProduceFinalFiles(int durationSeconds, int attachedTracks, List<CaptureTrack> session,
            string mixedPath, bool sessionWasLive)
        {
            var tracks = new List<CaptureTrack>();
            foreach (var track in session)
            {
                if (HasAudio(track.TempPath)) tracks.Add(track);
            }

            if (!sessionWasLive)
            {
                // 会话从没 BeginSession 过（挂断落在采集设备还没开好的那几秒里）。
                // 这时采到的几百毫秒不是"一通通话"，混出来只会是录音目录里一个莫名的文件；
                // 结束事件照旧要发（界面和托盘靠它复位），但产物不落盘。
                _logms.LogDetail("通话在采集设备就绪之前已经结束，本次不生成录音文件（临时轨直接清理）", _softwareName);
                DeleteTempTracks(session);
                return;
            }

            int microphoneTracks = tracks.Count(t => t.Kind == TrackKind.Microphone);
            int systemTracks = tracks.Count - microphoneTracks;

            _logms.LogDetail(
                $"录音概况: 时长≈{durationSeconds}秒, 挂载系统声音路数={attachedTracks}, 有效音轨: 麦克风={microphoneTracks}段 系统声音={systemTracks}段",
                _softwareName);

            if (tracks.Count == 0)
            {
                _logms.LogError(
                    "所有音轨都没有数据，本次录音没有可用内容。请检查：麦克风权限是否被关闭、默认录制/播放设备是否可用、" +
                    "日志里采集格式是否与端点混音格式不一致。",
                    _softwareName);
                DeleteTempTracks(session);
                return;
            }

            try
            {
                BuildMixedFile(tracks, microphoneTracks, attachedTracks, mixedPath);
            }
            catch (Exception ex)
            {
                // 先重试一次：实测过临时轨文件被"迟到挂载"的采集器/写入器还攥着而抛 IOException，
                // 那种句柄几秒内就会自己放开，直接放弃就把一次能救的录音判死了。
                Exception? retryError = null;
                try
                {
                    Thread.Sleep(Math.Max(0, GetIntSetting("混音失败重试延迟毫秒", 600)));
                    BuildMixedFile(tracks, microphoneTracks, attachedTracks, mixedPath);
                    _logms.LogWarning($"混音首次失败但重试成功: {ex.Message}", _softwareName);
                    FinishTracks(tracks, session);
                    return;
                }
                catch (Exception rex)
                {
                    retryError = rex;
                }

                // 多轨格式差异过大无法混音时，至少把各条轨各自保留成可用文件
                _logms.LogError($"混音失败，改为分别保留独立音轨文件: {ex.Message}（重试: {retryError?.Message}）",
                    _softwareName, ex);
                PreserveTrackFiles(tracks, session);
                return;
            }

            FinishTracks(tracks, session);
        }

        private void BuildMixedFile(List<CaptureTrack> tracks, int microphoneTracks, int attachedTracks,
            string mixedPath)
        {
            var readers = new List<WaveFileReader>();
            // 落在本次收尾定格的那个文件名上，不读字段：字段可能已经是下一通的输出名了
            string target = string.IsNullOrWhiteSpace(mixedPath) ? _outputMixedFileName : mixedPath;
            try
            {
                foreach (var track in tracks) readers.Add(new WaveFileReader(track.TempPath));

                int targetRate = readers.Max(r => r.WaveFormat.SampleRate);
                int targetChannels = Math.Min(2, Math.Max(1, readers.Max(r => r.WaveFormat.Channels)));
                // 路数越多单路音量越低，避免叠加削波
                float perTrack = Math.Min(0.7f, Math.Max(0.25f, 1.4f / readers.Count));

                _logms.LogDetail(
                    $"混音目标格式: {targetRate}Hz/{targetChannels}声道, 输入路数={readers.Count}, 单路音量={perTrack:F2}",
                    _softwareName);

                if (readers.Count == 1)
                {
                    // 只有一条轨：不做衰减，直接转码。
                    // 但 >2 声道必须先下混：MP3(LAME) 根本不接受多于 2 声道，
                    // 5.1/7.1 扬声器或多声道声卡上"单轨"也会走到这里。
                    ISampleProvider single = readers[0].ToSampleProvider();
                    if (single.WaveFormat.Channels > 2)
                        single = new DownmixSampleProvider(single, 2);
                    WriteProvider(single, target, _sessionFormat);
                }
                else
                {
                    var providers = readers
                        .Select(r => Normalize(r.ToSampleProvider(), targetRate, targetChannels, perTrack))
                        .ToArray();
                    // 绝不能设 ReadFully=true：那样 MixingSampleProvider 会把已结束的输入当静音继续填满，
                    // 永不返回 0，落盘循环会一直写到 "WAV file too large"。默认false 才能在所有轨读完时结束。
                    var mixer = new MixingSampleProvider(providers);
                    WriteProvider(mixer, target, _sessionFormat);
                }

                _logms.LogMessage(
                    $"录音文件已保存: {target}" +
                    (attachedTracks > 0 ? "" : "（本次仅包含麦克风(本端)声音）"),
                    _softwareName);
            }
            finally
            {
                foreach (var reader in readers) reader.Dispose();
            }
        }

        /// <summary>按「保留独立录音文件」配置决定是转码留存各轨，还是清理临时轨</summary>
        private void FinishTracks(List<CaptureTrack> tracks, List<CaptureTrack> session)
        {
            if (GetBoolSetting("保留独立录音文件", false))
            {
                PreserveTrackFiles(tracks, session);
                return;
            }

            DeleteTempTracks(session);
        }

        /// <summary>
        /// 把各条临时 WAV 转成用户选择的格式保留下来。
        /// 只有转码成功的轨才删除临时文件：编码失败（LAME 原生库加载失败、磁盘满、目录只读、
        /// 多声道等）时临时 wav 是唯一副本，删掉就等于把整通录音丢了。
        /// </summary>
        private void PreserveTrackFiles(List<CaptureTrack> tracks, List<CaptureTrack> session)
        {
            var kept = new List<string>();
            var failed = new List<string>();

            foreach (var track in tracks)
            {
                if (!HasAudio(track.TempPath)) continue;
                try
                {
                    using (var reader = new WaveFileReader(track.TempPath))
                    {
                        ISampleProvider provider = reader.ToSampleProvider();
                        // MP3 只接受 1/2 声道；保留独立文件同样要能处理 5.1/7.1 这类端点
                        if (provider.WaveFormat.Channels > 2)
                            provider = new DownmixSampleProvider(provider, 2);
                        WriteProvider(provider, track.FinalPath, _sessionFormat);
                    }

                    kept.Add(Path.GetFileName(track.FinalPath));
                    // 必须等 reader 释放后再删：Windows 上文件还被读句柄占着时删除会失败
                    DeleteFileSafe(track.TempPath);
                }
                catch (Exception ex)
                {
                    failed.Add(track.TempPath);
                    _logms.LogWarning(
                        $"保留{track.Label}独立文件失败: {ex.Message}；临时文件已保留：{track.TempPath}",
                        _softwareName);
                }
            }

            // 没有内容（只有 WAV 头）的轨没有保留价值，直接清掉
            foreach (var track in session)
            {
                if (!tracks.Contains(track)) DeleteFileSafe(track.TempPath);
            }

            if (kept.Count > 0)
                _logms.LogMessage($"已保留独立录音文件: {string.Join(", ", kept)}", _softwareName);
            if (failed.Count > 0)
                _logms.LogWarning(
                    $"有 {failed.Count} 条临时音轨转码失败，已原样保留（可手动改扩展名或用其他工具转换）：" +
                    string.Join(", ", failed.Select(Path.GetFileName)),
                    _softwareName);
        }

        /// <summary>
        /// 把任意声道数下混到 1/2 声道。5.1/7.1 扬声器、4 声道 USB 声卡、多声道麦克风阵列的
        /// 混音格式都会超过 2 声道，而 NAudio 自带只支持 1↔2 的转换、LAME 也只接受 1/2 声道。
        /// 这里按"所有声道取平均"下混：单声道内容被上混到中置声道时也不会丢（输出为双声道同内容）。
        /// </summary>
        private sealed class DownmixSampleProvider : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly int _from;
            private readonly int _to;
            private float[] _sourceBuffer = Array.Empty<float>();

            public DownmixSampleProvider(ISampleProvider source, int targetChannels)
            {
                _source = source;
                _from = Math.Max(1, source.WaveFormat.Channels);
                _to = Math.Max(1, Math.Min(2, targetChannels));
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, _to);
            }

            public WaveFormat WaveFormat { get; }

            public int Read(float[] buffer, int offset, int count)
            {
                int frames = count / _to;
                if (frames <= 0) return 0;

                int needed = frames * _from;
                if (_sourceBuffer.Length < needed) _sourceBuffer = new float[needed];

                int read = _source.Read(_sourceBuffer, 0, needed);
                int sourceFrames = read / _from;
                if (sourceFrames <= 0) return 0;

                for (int i = 0; i < sourceFrames; i++)
                {
                    int sourceBase = i * _from;
                    float sum = 0;
                    for (int c = 0; c < _from; c++) sum += _sourceBuffer[sourceBase + c];
                    float value = sum / _from;

                    int targetBase = offset + i * _to;
                    for (int c = 0; c < _to; c++) buffer[targetBase + c] = value;
                }

                return sourceFrames * _to;
            }
        }

        /// <summary>采样率/声道统一 + 音量，保证 MixingSampleProvider 各输入格式一致</summary>
        private static ISampleProvider Normalize(ISampleProvider provider, int rate, int channels, float volume)
        {
            if (provider.WaveFormat.SampleRate != rate)
                provider = new WdlResamplingSampleProvider(provider, rate);

            int from = provider.WaveFormat.Channels;
            if (from != channels)
            {
                if (from == 1 && channels == 2)
                    provider = new MonoToStereoSampleProvider(provider);
                else if (from == 2 && channels == 1)
                    provider = new StereoToMonoSampleProvider(provider);
                else if (from > channels)
                    // 4/6/8 声道（5.1/7.1、多声道声卡/麦克风阵列）：平均下混。
                    // 以前这里直接抛异常，导致整段混音失败并回退到"分别保留"。
                    provider = new DownmixSampleProvider(provider, channels);
                else
                    throw new NotSupportedException($"不支持从 {from} 声道转换到 {channels} 声道");
            }

            return new VolumeSampleProvider(provider) { Volume = volume };
        }

        /// <summary>把一路音频写成最终文件：WAV 用 16bit PCM，MP3 用 LAME</summary>
        private void WriteProvider(ISampleProvider provider, string filePath, AudioFormat format)
        {
            if (format == AudioFormat.WAV)
            {
                WaveFileWriter.CreateWaveFile16(filePath, provider);
                return;
            }

            var pcm16 = new SampleToWaveProvider16(provider);
            using var writer = new LameMP3FileWriter(filePath, pcm16.WaveFormat, LAMEPreset.STANDARD);
            Pump(pcm16, writer);
        }

        /// <summary>NAudio 2.2.1 没有公开的 provider→stream 拷贝扩展，这里自己泵</summary>
        private static void Pump(IWaveProvider source, Stream target)
        {
            int chunk = Math.Max(source.WaveFormat.AverageBytesPerSecond, 1);
            var buffer = new byte[chunk];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                target.Write(buffer, 0, read);
            }
        }

        private static bool HasAudio(string? path)
        {
            try
            {
                // WAV 头部就占约 44 字节，只有头说明一个样本都没写进来
                return !string.IsNullOrEmpty(path) && File.Exists(path) && new FileInfo(path).Length > 64;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>删除这批音轨的临时 wav。只认传进来的这份快照，不看 _tracks：新会话插队时清共享列表不能把别人的清理范围一起改掉。</summary>
        private void DeleteTempTracks(List<CaptureTrack> session)
        {
            foreach (var track in session) DeleteFileSafe(track.TempPath);
        }

        private void DeleteFileSafe(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;

            for (int i = 0; i < 3; i++)
            {
                try
                {
                    File.Delete(filePath);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(200);
                }
                catch (Exception ex)
                {
                    _logms.LogWarning($"删除临时文件 {Path.GetFileName(filePath)} 失败: {ex.Message}", _softwareName);
                    return;
                }
            }

            _logms.LogWarning($"删除临时文件 {Path.GetFileName(filePath)} 失败: 文件可能被占用", _softwareName);
        }

        // ------------------------------------------------------------------
        // 配置与诊断
        // ------------------------------------------------------------------

        private int NewTempSeq() => Interlocked.Increment(ref _tempSeq);

        /// <summary>等默认端点可用的最长时间；0 表示不等</summary>
        private int DeviceWaitMs() => GetIntSetting("录音设备等待毫秒", 2500);

        private int DevicePollMs() => GetIntSetting("录音设备轮询毫秒", 300);

        private int ReconnectDelayMs() => GetIntSetting("端点重建重连延迟毫秒", 900);

        private int MaxRecoverAttempts() => GetIntSetting("端点重建重连次数上限", 5);

        /// <summary>
        /// 麦克风重连间隔：越试越慢；如果系统压根没有默认录制端点（设备被手机占走的典型状态），
        /// 直接拉长到"端点缺失重连间隔毫秒"，改由默认设备变更事件来推进——
        /// 反复对免提端点做激活只会加重蓝牙抖动，那正是用户反馈的"助手一开电话就坏"。
        /// </summary>
        private int MicrophoneRecoveryDelayMs(int attempt)
        {
            int baseMs = ReconnectDelayMs();
            int slow = Math.Max(baseMs, GetIntSetting("端点缺失重连间隔毫秒", 8000));

            // 快试配额用尽后不再密集激活端点：改成长间隔探针并逐级加倍(封顶 60 秒)，
            // 真正的恢复由默认设备变更事件推进。反复敲免提端点只会加重蓝牙抖动。
            if (attempt >= MaxRecoverAttempts())
            {
                int extra = attempt - MaxRecoverAttempts();
                return (int)Math.Min(60000, (long)slow << Math.Min(3, extra));
            }

            if (!_micEndpointExists) return slow;

            return Math.Min(8000, baseMs * Math.Min(4, attempt + 1));
        }

        private bool AllowAutoReconnect() => GetBoolSetting("端点重建后自动重连", true);

        /// <summary>
        /// 设置里手动指定的优先录音设备（空 = 自动跟随系统默认）。
        /// 每次开设备都重新读，用户改完下一通就生效，不需要重启。
        /// </summary>
        private static string PreferredCaptureDeviceName()
        {
            try
            {
                string raw = ConfigurationHelper.GetSetting("优先录音设备");
                return string.IsNullOrWhiteSpace(raw) || raw == "NULL" ? "" : raw.Trim();
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// 「优先录音设备」配置值的分隔符。新格式为 "物理设备名||端点显示名"：
        /// 同一物理设备上的多个采集端点（麦克风/立体声混音/线路输入）靠端点名区分，
        /// 蓝牙回切后端点名变了再按设备名找回；老配置的单个名字按两段同名兼容。
        /// </summary>
        private const string PreferredDeviceSeparator = "||";

        /// <summary>把配置值拆成"物理设备名"和"端点显示名"；老格式两段相同</summary>
        private static void SplitPreferredDevice(string raw, out string deviceName, out string friendlyName)
        {
            deviceName = (raw ?? "").Trim();
            friendlyName = deviceName;
            if (deviceName.Length == 0) return;

            int index = deviceName.IndexOf(PreferredDeviceSeparator, StringComparison.Ordinal);
            if (index <= 0 || index + PreferredDeviceSeparator.Length >= deviceName.Length) return;

            friendlyName = deviceName.Substring(index + PreferredDeviceSeparator.Length).Trim();
            deviceName = deviceName.Substring(0, index).Trim();
        }

        private bool AllowAlternativeCaptureDevice() => GetBoolSetting("端点丢失时改用其他录音设备", false);

        /// <summary>
        /// 电脑上除了那个失效的默认录制端点之外，还有没有当下就能用的麦克风。
        /// 只为"要不要提示用户去开那个开关"服务，所以拿到答案立刻把设备对象释放掉，不多占一个句柄。
        /// </summary>
        private static bool HasAlternativeCaptureDevice()
        {
            var device = AudioDeviceScanner.FindActiveAlternative(DataFlow.Capture, null);
            if (device == null) return false;
            try { device.Dispose(); } catch { }
            return true;
        }

        /// <summary>
        /// "麦克风端点找不到"这句话要说得完：多点耳机回切后最常见的状态就是耳机那路采集端点没了，
        /// 而这时电脑往往还有别的麦克风可用。开关只在"确实有备胎、且用户还没打开"时才提一句；
        /// 没有备胎或用户已经打开时不提，免得把提示变成噪声。
        /// </summary>
        private static string BuildMissingMicHint(bool alternativeAvailable, bool fallbackOn)
        {
            if (!alternativeAvailable || fallbackOn) return "";
            return "；电脑上还有其他可用的麦克风，可在设置里打开「端点丢失时改用其他录音设备」，改用别的麦克风录音";
        }

        /// <summary>
        /// 失败诊断用：当前默认端点是谁。录制方向要连通信角色一起看，
        /// 否则"默认角色指针失效、通信角色正常"这种现场会被误写成"没有麦克风"。
        /// </summary>
        private string CurrentEndpointDescription(DataFlow flow)
        {
            try
            {
                using var device = AudioDeviceScanner.OpenDefault(
                    flow, flow == DataFlow.Capture ? Role.Console : Role.Multimedia);
                var info = AudioDeviceScanner.Describe(device);
                if (info.Id.Length > 0 || flow != DataFlow.Capture)
                    return info.Id.Length == 0 ? "(无)" : info.FriendlyName;

                using var communication = AudioDeviceScanner.OpenDefault(DataFlow.Capture, Role.Communications);
                var communicationInfo = AudioDeviceScanner.Describe(communication);
                return communicationInfo.Id.Length == 0
                    ? "(无)"
                    : $"默认角色=无；通信角色={communicationInfo.FriendlyName}";
            }
            catch
            {
                return "(读取失败)";
            }
        }

        private static string ExtOf(AudioFormat format) => format == AudioFormat.MP3 ? "mp3" : "wav";

        /// <summary>
        /// 只有用户显式打开"强制使用固定录音格式"时才覆盖端点混音格式。
        /// 老配置里的 音频采样率=48000 / 声道数=2 默认不再生效，避免继续踩蓝牙端点。
        /// 读配置失败绝不能让录音起不来：任何异常都退回"跟随设备混音格式"。
        /// 是否真的套用还要过 <see cref="AudioDeviceScanner.SupportsFormat"/> 这一关。
        /// </summary>
        private static WaveFormat? ResolveForcedFormat(AudioEndpointInfo endpoint)
        {
            try
            {
                if (!GetBoolSetting("强制使用固定录音格式", false)) return null;

                int sampleRate = GetIntSetting("音频采样率", endpoint.SampleRate > 0 ? endpoint.SampleRate : 48000);
                int channels = GetIntSetting("声道数", endpoint.Channels > 0 ? endpoint.Channels : 2);
                return new WaveFormat(sampleRate, 16, channels);
            }
            catch
            {
                return null;
            }
        }

        private void WarnIfFormatMismatch(WaveFormat captureFormat, AudioEndpointInfo endpoint, string which)
        {
            if (endpoint.FormatUnavailable) return;
            if (captureFormat.SampleRate == endpoint.SampleRate && captureFormat.Channels == endpoint.Channels) return;

            _logms.LogWarning(
                $"{which}采集格式({Describe(captureFormat)})与端点混音格式({endpoint.MixDescription})不一致，" +
                "录出的音轨可能出现变速/错位；请关闭「强制使用固定录音格式」以跟随设备。",
                _softwareName);
        }

        private static string Describe(WaveFormat? format) =>
            format == null ? "未知" : $"{format.SampleRate}Hz/{format.Channels}声道/{format.BitsPerSample}bit/{format.Encoding}";

        /// <summary>记住"上次真正录到声音的设备名"的配置键</summary>
        private const string LastCaptureDeviceKey = "上次录音设备";

        /// <summary>
        /// 默认录制指针坏掉时（多点回切最常见的收尾状态），设备名是唯一还能"找回同一台耳机"的线索。
        /// 它存盘，所以"关掉软件重开"之后依然认得该找谁——那正是用户反馈里重开也不好的那一段。
        /// </summary>
        private void RememberCaptureDevice(string? deviceName)
        {
            try
            {
                string name = (deviceName ?? "").Trim();
                if (name.Length == 0 || name.Equals(_lastCaptureDeviceName, StringComparison.OrdinalIgnoreCase))
                    return;

                _lastCaptureDeviceName = name;
                ConfigurationHelper.SetSetting(LastCaptureDeviceKey, name);
                _logms.LogDetail($"已记住录音设备「{name}」，默认录制端点再失效就按它找回新端点", _softwareName);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"记住录音设备失败(不影响本次录音): {ex.Message}", _softwareName);
            }
        }

        private static string ReadLastCaptureDeviceName()
        {
            try
            {
                string raw = ConfigurationHelper.GetSetting(LastCaptureDeviceKey);
                return string.IsNullOrWhiteSpace(raw) || raw == "NULL" ? "" : raw.Trim();
            }
            catch
            {
                return "";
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

        private static bool GetBoolSetting(string key, bool defaultValue)
        {
            try
            {
                string raw = ConfigurationHelper.GetSetting(key);
                return bool.TryParse(raw, out bool value) ? value : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        /// <summary>
        /// 输出运行环境。必须在**没拿会话锁**的时候调用：这里第二段在 Debug 等级下要枚举全部音频端点，
        /// 本机实测 51 个端点要 3 秒左右 —— 抱在会话锁里就等于让界面线程和停止快捷键排在三秒后面
        /// （实测：开录那一刻 IsRecording() 最坏要等 2953ms）。
        /// 全量端点表还改成后台输出：它是给排查用的快照，晚几百毫秒落地没有影响，
        /// 但不该把"打开麦克风"这件事本身拖慢 3 秒（那会吃掉通话开头几秒，也放大"设备没开好就挂断"的窗口）。
        /// </summary>
        private void LogRunEnvironment(string softwareName)
        {
            string tag = string.IsNullOrWhiteSpace(softwareName) ? _softwareName : softwareName;
            try
            {
                string? version = Assembly.GetExecutingAssembly().GetName().Version?.ToString();
                _logms.LogDetail(
                    $"运行环境: 系统={RuntimeInformation.OSDescription}, 64位={Environment.Is64BitOperatingSystem}, 运行时=.NET {Environment.Version}, 程序版本={version ?? "未知"}, 管理员={IsRunningAsAdministrator()}",
                    tag);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"获取运行环境信息失败: {ex.Message}", tag);
            }

            try
            {
                // 开录之前先记下"这两个默认端点上此刻已经有哪些音频会话、属于哪个进程"。
                // 用户的场景里最难从日志判定的一半就是这个：耳机切回电脑后助手和微信冲突，
                // 到底是端点没回来，还是回来了但被通话软件占着——这一行直接分开这两种处置。
                // 只读默认端点 + 会话清单（毫秒级），不像全量设备表那样要几秒，所以按 Info 记录。
                string playSessions = AudioDeviceScanner.EndpointSessions(DataFlow.Render);
                string captureSessions = AudioDeviceScanner.EndpointSessions(DataFlow.Capture);
                _logms.LogDetail($"端点上的音频会话: 播放={playSessions} | 录制={captureSessions}", tag);
            }
            catch (Exception ex)
            {
                _logms.LogDebug($"读取端点音频会话失败(不影响录音): {ex.Message}", tag);
            }

            try
            {
                // 只有 Debug 等级才真的枚举全部端点：这台机器实测有 51 个端点，枚举要 3 秒左右。
                // 光"丢到后台"还不够 —— 3.9.24 就这么干过，结果 100 轮连打的 fuzz 里 5 轮留下
                // 还挂在端点上的采集器（orphan=5）：每通都 fire-and-forget 一份 3 秒的全量枚举，
                // 它们自己叠起来，还和收尾那一路 Dispose（要 Join 采集线程）抢线程/抢音频栈，
                // 3 秒释放预算到点就被判超时。诊断打印不许和释放路径抢资源，所以这里：
                // ① 单飞（同一时刻最多一份）；② 限流（30 秒内只跑一份，排查要的是一份现场快照，不是 100 份）。
                if (!_logms.IsDebugEnabled) return;
                if (!TryClaimHeavyForensics())
                {
                    Interlocked.Increment(ref _endpointTableSkipped);
                    _logms.LogDebug("全量音频设备表跳过（已有一份全量枚举在跑）", tag);
                    return;
                }

                long now = Environment.TickCount64;
                int forensicsIntervalMs = Math.Max(1000, GetIntSetting("设备取证最小间隔毫秒", EndpointTableMinIntervalMs));
                if (now - Interlocked.Read(ref _endpointTableLastTicks) < forensicsIntervalMs)
                {
                    Interlocked.Increment(ref _endpointTableSkipped);
                    ReleaseHeavyForensics();
                    _logms.LogDebug($"全量音频设备表跳过（{forensicsIntervalMs / 1000} 秒内已经打过一份）", tag);
                    return;
                }

                Interlocked.Exchange(ref _endpointTableLastTicks, now);
                string snapshotTag = tag;
                _ = Task.Run(() =>
                {
                    try
                    {
                        Interlocked.Increment(ref _endpointTableRuns);
                        foreach (var info in AudioDeviceScanner.SnapshotAll())
                            _logms.LogDebug($"音频设备: {info}", snapshotTag);
                    }
                    catch (Exception ex)
                    {
                        _logms.LogWarning($"枚举音频设备失败(不影响录音): {ex.Message}", snapshotTag);
                    }
                    finally
                    {
                        ReleaseHeavyForensics();
                    }
                });
            }
            catch (Exception ex)
            {
                // 认领成功但没能派出去时要把认领还回去，否则这份"单飞"标志永远立着，
                // 之后每次开录都只会打一行"跳过"，全量设备表这个取证手段就悄悄废了。
                ReleaseHeavyForensics();
                _logms.LogWarning($"枚举音频设备失败(不影响录音): {ex.Message}", tag);
            }
        }

        /// <summary>
        /// "逐台读系统里所有音频端点"这类重取证动作的全进程单飞标志。
        /// 本机实测一份要 3 秒左右（51 台，含 NotPresent 的和读属性失败的），
        /// 而它抢的正是录音收尾要用的音频栈与线程：同时跑两份以上时，
        /// 3.9.24 的 fuzz 实测 100 轮里 5 轮留下没放开的采集器（orphan=5）。
        /// 所以任何一处重取证开始前都先在这里认领，拿不到就跳过并在日志里说明。
        /// </summary>
        private static int _heavyForensicsInFlight;

        private static bool TryClaimHeavyForensics() =>
            Interlocked.CompareExchange(ref _heavyForensicsInFlight, 1, 0) == 0;

        private static void ReleaseHeavyForensics() => Interlocked.Exchange(ref _heavyForensicsInFlight, 0);

        /// <summary>
        /// 给服务层用的同一把单飞闸：整个进程里"逐台读所有音频端点"这类重取证动作同时只许有一份在跑。
        /// 分开两把闸等于没有闸——两处叠起来照样是 3 秒 ×2 的音频栈抢占。
        /// </summary>
        public static bool TryClaimDeviceForensics() => TryClaimHeavyForensics();

        public static void ReleaseDeviceForensics() => ReleaseHeavyForensics();

        /// <summary>全量设备表两次真正枚举之间的最小间隔默认值（实际值读配置「设备取证最小间隔毫秒」）</summary>
        private const int EndpointTableMinIntervalMs = 30000;

        private static long _endpointTableLastTicks;
        private static int _endpointTableRuns;
        private static int _endpointTableSkipped;

        /// <summary>给自动化用例读的两个计数：证明"单飞+限流"真的在起作用，而不是每次照样枚举 51 台</summary>
        public static int EndpointTableRuns => Volatile.Read(ref _endpointTableRuns);

        public static int EndpointTableSkipped => Volatile.Read(ref _endpointTableSkipped);

        private static bool IsRunningAsAdministrator()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }
}
