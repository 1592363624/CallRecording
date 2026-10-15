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
    /// 五条硬性约定，都是排查到的实际故障换来的：
    /// 1. 采集格式默认取端点自身的混音格式，不再硬编码 48000Hz/2声道。
    ///    蓝牙耳机免提麦克风端点常为 16000Hz/单声道，硬塞 48k 立体声会命中 IsFormatSupported=False，
    ///    轻则两轨数据错位，重则逼系统重建端点导致通话双端无声。
    /// 2. 麦克风流是本次会话的主人，系统声音只是附属：某一路挂不上或中途因端点重建死掉，
    ///    只丢掉那一路，不拖垮整段录音。
    /// 3. 采集对象的释放（NAudio 内部会 Join 采集线程）一律放到独立线程执行，
    ///    绝不在其自身的 RecordingStopped 回调里释放，否则会自锁。
    /// 4. 通话时对方声音走的是 Communications 角色端点；它和 Multimedia 角色不是同一个设备时，
    ///    只抓 Multimedia 会得到一条静音轨（表现为"录音里没有对方声音"）。所以两个角色分别各挂一路。
    /// 5. 编码/混音全部放在停止之后的后台线程，音频线程上只做入队。
    /// </summary>
    public class Recorder
    {
        public enum AudioFormat
        {
            MP3,
            WAV
        }

        private struct AudioChunk
        {
            public byte[] Buffer;
            public int BytesRecorded;
            /// <summary>-1 表示麦克风，其余为 <see cref="_systemTracks"/> 中的下标</summary>
            public int TrackIndex;
        }

        /// <summary>一路系统声音采集（loopback）的完整生命周期</summary>
        private sealed class SystemSoundTrack
        {
            public string Label = "";
            public string RoleSuffix = "";
            public DataFlow Flow = DataFlow.Render;
            public Role Role;
            public MMDevice? Device;
            public WasapiLoopbackCapture? Capture;
            public WaveFileWriter? Writer;
            public string TempPath = "";
            public string FinalPath = "";
            /// <summary>已成功启动且未被摘除</summary>
            public bool Alive;
            /// <summary>已写入队列、等待落到 Writer 的字节数（用于判断是否有内容）</summary>
            public long BytesQueued;
        }

        private readonly object _lockObject = new();
        private readonly Logms _logms;
        private volatile bool _isRecording;
        private volatile bool _isPaused;
        private volatile bool _finalized;
        private volatile bool _finalizeStarted;
        // 用户主动停止：用于区分"用户停止"和"播放端点被系统拆掉"
        private volatile bool _stoppingByUser;
        private DateTime _recordingStartTime;
        private string _softwareName = "录音器";
        private string _savePath = "";

        private WasapiCapture? _microphoneSource;
        // 采集端点对象由本类持有，释放采集器之后再释放它们（NAudio 构造时会取走它的 AudioClient）
        private MMDevice? _microphoneDevice;
        private WaveFileWriter? _microphoneTrackWriter;

        private readonly List<SystemSoundTrack> _systemTracks = new();

        private string _outputMixedFileName = "";
        private string _outputMicrophoneFileName = "";
        private string _tempMicrophonePath = "";
        private AudioFormat _selectedFormat;

        // 异步写入组件
        private ConcurrentQueue<AudioChunk>? _writeQueue;
        private CancellationTokenSource? _writeCts;
        private ManualResetEventSlim? _writeLoopFinished;

        /// <summary>录音会话结束（文件句柄已释放；混音转码在后台继续）</summary>
        public event EventHandler? RecordingStopped;

        public Recorder(Logms logms, AudioFormat selectedFormat)
        {
            _logms = logms;
            _selectedFormat = selectedFormat;
        }

        public void UpdateAudioFormat(AudioFormat newFormat)
        {
            _selectedFormat = newFormat;
        }

        /// <summary>当前仍有数据的系统声音路数（0 即仅麦克风模式）</summary>
        public int SystemSoundTrackCount => _systemTracks.Count(t => t.Alive);

        /// <summary>当前是否已挂载系统声音采集</summary>
        public bool IsCapturingSystemSound => SystemSoundTrackCount > 0;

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
        public bool StartMicrophone(string savePath, string softwareName, out string errorMessage)
        {
            errorMessage = string.Empty;

            lock (_lockObject)
            {
                if (_isRecording)
                {
                    // 目标状态已满足：窗口监控可能重复触发，按成功处理，避免重复弹通知
                    // 界面只保留「录音服务」那一条，这里进文件
                    _logms.LogDetail("当前已在录音中，忽略本次启动请求", softwareName);
                    return true;
                }

                _softwareName = string.IsNullOrWhiteSpace(softwareName) ? "录音器" : softwareName;
                _savePath = savePath;
                _finalized = false;
                _finalizeStarted = false;
                _stoppingByUser = false;
                _systemTracks.Clear();

                string ext = ExtOf(_selectedFormat);
                _outputMixedFileName = Utils.GenerateFilename(savePath, _softwareName + "_mixed", ext);
                _outputMicrophoneFileName = Utils.GenerateFilename(savePath, _softwareName + "_microphone", ext);
                string mixedBase = Path.ChangeExtension(_outputMixedFileName, null)!;
                _tempMicrophonePath = mixedBase + ".microphone.tmp.wav";

                _logms.LogDetail($"录音启动请求: 标识={_softwareName}, 保存目录={savePath}, 输出格式={_selectedFormat}",
                    _softwareName);
                LogRunEnvironment();

                // 1. 默认录制端点（Console 角色，与 NAudio 的默认选择一致）
                _microphoneDevice = AudioDeviceScanner.OpenDefault(DataFlow.Capture, Role.Console);
                var captureInfo = AudioDeviceScanner.Describe(_microphoneDevice);
                if (_microphoneDevice == null || captureInfo.FormatUnavailable)
                {
                    errorMessage = "未找到可用的麦克风(录制)设备";
                    _logms.LogError($"{errorMessage}；当前录制端点={captureInfo.FriendlyName}", _softwareName);
                    _microphoneDevice?.Dispose();
                    _microphoneDevice = null;
                    return false;
                }

                _logms.LogDetail($"麦克风端点: {captureInfo}", _softwareName);

                try
                {
                    _writeQueue = new ConcurrentQueue<AudioChunk>();
                    _writeCts = new CancellationTokenSource();
                    _writeLoopFinished = new ManualResetEventSlim(false);
                    _ = Task.Run(() => WriteLoop(_writeCts.Token));

                    // 2. 采集格式默认跟随端点混音格式（WasapiCapture 构造时已取好 MixFormat）
                    _microphoneSource = new WasapiCapture(_microphoneDevice);
                    WaveFormat? forced = ResolveForcedFormat(captureInfo);
                    if (forced != null) _microphoneSource.WaveFormat = forced;
                    WarnIfFormatMismatch(_microphoneSource.WaveFormat, captureInfo, "麦克风");

                    _microphoneTrackWriter = new WaveFileWriter(_tempMicrophonePath, _microphoneSource.WaveFormat);
                    _microphoneSource.DataAvailable += OnMicrophoneDataAvailable;
                    _microphoneSource.RecordingStopped += OnMicrophoneStopped;
                    _microphoneSource.StartRecording();

                    _isRecording = true;
                    GlobalsVariables.是否正在录音 = true;
                    _isPaused = false;
                    _recordingStartTime = DateTime.Now;

                    _logms.LogDetail(
                        $"麦克风采集中已启动: 设备={captureInfo.FriendlyName}, 采集格式={Describe(_microphoneSource.WaveFormat)}",
                        _softwareName);
                    Utils.通话监控次数add();
                    return true;
                }
                catch (Exception ex)
                {
                    errorMessage = $"初始化麦克风采集失败: {ex.Message}";
                    _logms.LogError($"初始化麦克风采集时发生异常: {ex.Message}", _softwareName, ex);
                    _isRecording = false;
                    GlobalsVariables.是否正在录音 = false;
                    // 先停写入线程并关闭文件句柄，再删临时文件；采集器放到别的线程释放（Dispose 会 Join 采集线程）
                    ShutdownWriteLoop();
                    DisposeWriters();
                    DeleteTempTracks();
                    DisposeSourcesOnWorker();
                    return false;
                }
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

            lock (_lockObject)
            {
                if (!_isRecording || _finalized)
                {
                    errorMessage = "麦克风未处于采集状态，跳过系统声音采集";
                    return false;
                }

                if (IsCapturingSystemSound) return true;

                var candidates = BuildRenderCandidates();
                foreach (var (role, label, roleSuffix) in candidates)
                {
                    AttachOneTrack(role, label, roleSuffix);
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
        private void AttachOneTrack(Role role, string label, string roleSuffix)
        {
            var track = new SystemSoundTrack
            {
                Label = label,
                RoleSuffix = roleSuffix,
                Flow = DataFlow.Render,
                Role = role
            };

            int index;
            lock (_lockObject)
            {
                index = _systemTracks.Count;
                _systemTracks.Add(track);
            }

            track.Device = AudioDeviceScanner.OpenDefault(DataFlow.Render, role);
            var info = AudioDeviceScanner.Describe(track.Device);
            if (track.Device == null || info.FormatUnavailable)
            {
                _logms.LogWarning($"{label}未挂载(设备不可用): {info.FriendlyName}", _softwareName);
                track.Device?.Dispose();
                track.Device = null;
                return;
            }

            _logms.LogDetail($"{label}端点: {info}", _softwareName);

            try
            {
                string baseName = Path.ChangeExtension(_outputMixedFileName, null)!;
                track.TempPath = $"{baseName}.system{index}.tmp.wav";
                track.FinalPath = Utils.GenerateFilename(_savePath, _softwareName + roleSuffix, ExtOf(_selectedFormat));

                track.Capture = new WasapiLoopbackCapture(track.Device);
                WaveFormat? forced = ResolveForcedFormat(info);
                if (forced != null) track.Capture.WaveFormat = forced;
                WarnIfFormatMismatch(track.Capture.WaveFormat, info, label);

                track.Writer = new WaveFileWriter(track.TempPath, track.Capture.WaveFormat);
                track.Capture.DataAvailable += (s, e) =>
                {
                    track.BytesQueued += e.BytesRecorded;
                    Enqueue(e, index);
                };
                track.Capture.RecordingStopped += (s, e) => OnSystemSoundStopped(track, e);
                track.Capture.StartRecording();
                track.Alive = true;

                _logms.LogDetail(
                    $"{label}采集(loopback)已启动: 设备={info.FriendlyName}, 采集格式={Describe(track.Capture.WaveFormat)}",
                    _softwareName);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"{label}采集启动失败(其余音轨继续): {ex.Message}", _softwareName);
                DetachTrack(track, closeWriter: true);
            }
        }

        /// <summary>明确不采集系统声音（策略=仅麦克风）时调用</summary>
        public void SkipSystemSoundCapture(string reason)
        {
            _logms.LogWarning($"本次不采集系统声音(仅录制麦克风): {reason}", _softwareName);
        }

        // ------------------------------------------------------------------
        // 采集回调
        // ------------------------------------------------------------------

        private void OnMicrophoneDataAvailable(object? sender, WaveInEventArgs e)
        {
            Enqueue(e, -1);
        }

        private void Enqueue(WaveInEventArgs e, int trackIndex)
        {
            var queue = _writeQueue;
            if (queue == null || _isPaused || e.BytesRecorded <= 0) return;

            var buffer = new byte[e.BytesRecorded];
            Array.Copy(e.Buffer, buffer, e.BytesRecorded);
            queue.Enqueue(new AudioChunk { Buffer = buffer, BytesRecorded = e.BytesRecorded, TrackIndex = trackIndex });
        }

        private void WriteLoop(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested || (_writeQueue != null && !_writeQueue.IsEmpty))
                {
                    if (_writeQueue?.TryDequeue(out var chunk) == true)
                    {
                        try
                        {
                            WaveFileWriter? writer = chunk.TrackIndex < 0
                                ? _microphoneTrackWriter
                                : (chunk.TrackIndex < _systemTracks.Count ? _systemTracks[chunk.TrackIndex].Writer : null);
                            writer?.Write(chunk.Buffer, 0, chunk.BytesRecorded);
                        }
                        catch
                        {
                            // 单次写入失败不中断整个录音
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
                try
                {
                    _microphoneTrackWriter?.Flush();
                    foreach (var track in _systemTracks) track.Writer?.Flush();
                }
                catch
                {
                }

                _writeLoopFinished?.Set();
            }
        }

        /// <summary>麦克风是会话主人：它停止即代表本次录音结束</summary>
        private void OnMicrophoneStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null)
                _logms.LogError($"麦克风采集中异常停止: {e.Exception.Message}", _softwareName, e.Exception);

            RequestFinalize();
        }

        /// <summary>
        /// 某一路系统声音停止：用户主动停止或会话已结束时交给麦克风那路收尾；
        /// 否则视为"播放端点被系统拆掉"（蓝牙协议切换的典型后果），只摘掉这一路，其余照常。
        /// 此处不释放采集对象（回调可能跑在该采集线程上，Dispose 会 Join 自己）。
        /// </summary>
        private void OnSystemSoundStopped(SystemSoundTrack track, StoppedEventArgs e)
        {
            if (_stoppingByUser || !_isRecording || _finalized) return;

            track.Alive = false;
            if (e.Exception != null)
                _logms.LogError(
                    $"{track.Label}采集中断(播放端点疑似被重建/卸载，常见于蓝牙耳机协议切换)，该路已摘除，其余音轨继续: {e.Exception.Message}",
                    _softwareName, e.Exception);
            else
                _logms.LogWarning($"{track.Label}采集中断，该路已摘除，其余音轨继续", _softwareName);

            lock (_lockObject)
            {
                DetachTrack(track, closeWriter: true);
            }

            if (SystemSoundTrackCount == 0)
                _logms.LogWarning("所有系统声音采集已中断，本次录音只剩麦克风(本端)声音", _softwareName);
        }

        // ------------------------------------------------------------------
        // 停止与收尾
        // ------------------------------------------------------------------

        public void StopRecording()
        {
            lock (_lockObject)
            {
                if (_finalized) return;

                _stoppingByUser = true;
                try
                {
                    // 与启动顺序相反：先摘系统声音再停麦克风，降低两端同时重建时蓝牙链路抖动的概率
                    foreach (var track in _systemTracks)
                    {
                        if (!track.Alive) continue;
                        try
                        {
                            track.Capture?.StopRecording();
                        }
                        catch (Exception ex)
                        {
                            _logms.LogWarning($"停止{track.Label}采集时异常: {ex.Message}", _softwareName);
                        }
                    }

                    if (_microphoneSource != null)
                    {
                        _microphoneSource.StopRecording();
                        _logms.LogDetail("麦克风采集中已请求停止", _softwareName);
                        // 正常收尾由 OnMicrophoneStopped 触发；再加一个看门狗，
                        // 防止设备异常时停止事件不回来导致会话永久卡在"录音中"
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(5000);
                            if (_finalized) return;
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
            int durationSeconds;
            int attachedTracks;
            lock (_lockObject)
            {
                if (_finalizeStarted) return;
                _finalizeStarted = true;
                _finalized = true;
                _isRecording = false;
                GlobalsVariables.是否正在录音 = false;
                _isPaused = false;
                // 会话从未真正开始过（启动就失败）时相减会得到负数并溢出成 int.MinValue
                attachedTracks = _systemTracks.Count(t => t.Alive || t.BytesQueued > 0);
                durationSeconds = _recordingStartTime == default
                    ? 0
                    : (int)Math.Round(Math.Max(0, (DateTime.Now - _recordingStartTime).TotalSeconds));
                _recordingStartTime = default;
            }

            // 释放采集器会 Join 采集线程，必须在别的线程上做
            Task.Run(() =>
            {
                try
                {
                    ShutdownWriteLoop();

                    lock (_lockObject)
                    {
                        DisposeWriters();
                    }

                    DisposeSourcesOnWorker().ContinueWith(_ =>
                    {
                        try
                        {
                            ProduceFinalFiles(durationSeconds, attachedTracks);
                        }
                        catch (Exception ex)
                        {
                            _logms.LogError($"生成最终录音文件时发生异常: {ex.Message}", _softwareName, ex);
                            DeleteTempTracks();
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

        /// <summary>在独立线程上释放所有采集器与端点对象（Dispose 内部会 Join 采集线程）</summary>
        private Task DisposeSourcesOnWorker()
        {
            WasapiCapture? mic = Interlocked.Exchange(ref _microphoneSource, null);
            MMDevice? captureDevice = Interlocked.Exchange(ref _microphoneDevice, null);
            var captures = new List<(WasapiLoopbackCapture? capture, MMDevice? device)>();

            lock (_lockObject)
            {
                foreach (var track in _systemTracks)
                {
                    captures.Add((track.Capture, track.Device));
                    track.Capture = null;
                    track.Device = null;
                }
            }

            return Task.Run(() =>
            {
                foreach (var (capture, device) in captures)
                {
                    try
                    {
                        capture?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logms.LogWarning($"释放系统声音采集器失败: {ex.Message}", _softwareName);
                    }

                    device?.Dispose();
                }

                try
                {
                    mic?.Dispose();
                }
                catch (Exception ex)
                {
                    _logms.LogWarning($"释放麦克风采集器失败: {ex.Message}", _softwareName);
                }

                captureDevice?.Dispose();
            });
        }

        private void ShutdownWriteLoop(int timeoutMs = 5000)
        {
            try
            {
                if (_writeCts != null && !_writeCts.IsCancellationRequested) _writeCts.Cancel();
                _writeLoopFinished?.Wait(timeoutMs);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"停止写入线程时发生异常: {ex.Message}", _softwareName);
            }
            finally
            {
                _writeQueue = null;
            }
        }

        private void DisposeWriters()
        {
            DisposeSafe(_microphoneTrackWriter, "麦克风临时轨");
            _microphoneTrackWriter = null;

            foreach (var track in _systemTracks)
            {
                DisposeSafe(track.Writer, track.Label + "临时轨");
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

        /// <summary>摘除一路系统声音：关闭它的写入器（可选），并把已写到的临时文件保留给收尾混音使用</summary>
        private void DetachTrack(SystemSoundTrack track, bool closeWriter)
        {
            track.Alive = false;
            if (!closeWriter) return;

            DisposeSafe(track.Writer, track.Label + "临时轨");
            track.Writer = null;
        }

        public void PauseRecording()
        {
            lock (_lockObject)
            {
                if (!_isRecording || _isPaused) return;
                _isPaused = true;
                GlobalsVariables.是否正在录音 = false;
                _logms.LogMessage("录音已暂停", _softwareName);
            }
        }

        public void ResumeRecording()
        {
            lock (_lockObject)
            {
                if (!_isRecording || !_isPaused) return;
                _isPaused = false;
                GlobalsVariables.是否正在录音 = true;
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

        private void ProduceFinalFiles(int durationSeconds, int attachedTracks)
        {
            var tracks = new List<SystemSoundTrack>();
            lock (_lockObject)
            {
                foreach (var track in _systemTracks)
                {
                    if (HasAudio(track.TempPath)) tracks.Add(track);
                }
            }

            bool hasMicrophone = HasAudio(_tempMicrophonePath);
            _logms.LogDetail(
                $"录音概况: 时长≈{durationSeconds}秒, 挂载系统声音路数={attachedTracks}, 有效系统声音轨={tracks.Count}, 麦克风轨={(hasMicrophone ? "有" : "无")}",
                _softwareName);

            if (!hasMicrophone && tracks.Count == 0)
            {
                _logms.LogError(
                    "所有音轨都没有数据，本次录音没有可用内容。请检查：麦克风权限是否被关闭、默认录制/播放设备是否可用、日志里采集格式是否与端点混音格式不一致。",
                    _softwareName);
                DeleteTempTracks();
                return;
            }

            try
            {
                BuildMixedFile(tracks, hasMicrophone, attachedTracks);
            }
            catch (Exception ex)
            {
                // 多轨格式差异过大无法混音时，至少把各条轨各自保留成可用文件
                _logms.LogError($"混音失败，改为分别保留独立音轨文件: {ex.Message}", _softwareName, ex);
                PreserveTrackFiles(tracks, hasMicrophone);
                return;
            }

            FinishTracks(tracks, hasMicrophone);
        }

        private void BuildMixedFile(List<SystemSoundTrack> systemTracks, bool hasMicrophone, int attachedTracks)
        {
            var readers = new List<WaveFileReader>();
            try
            {
                if (hasMicrophone) readers.Add(new WaveFileReader(_tempMicrophonePath));
                foreach (var track in systemTracks) readers.Add(new WaveFileReader(track.TempPath));

                int targetRate = readers.Max(r => r.WaveFormat.SampleRate);
                int targetChannels = Math.Min(2, Math.Max(1, readers.Max(r => r.WaveFormat.Channels)));
                // 路数越多单路音量越低，避免叠加削波
                float perTrack = Math.Min(0.7f, Math.Max(0.25f, 1.4f / readers.Count));

                _logms.LogDetail(
                    $"混音目标格式: {targetRate}Hz/{targetChannels}声道, 输入路数={readers.Count}, 单路音量={perTrack:F2}",
                    _softwareName);

                if (readers.Count == 1)
                {
                    // 只有一条轨：不做衰减，直接转码
                    WriteProvider(readers[0].ToSampleProvider(), _outputMixedFileName, _selectedFormat);
                }
                else
                {
                    var providers = readers
                        .Select(r => Normalize(r.ToSampleProvider(), targetRate, targetChannels, perTrack))
                        .ToArray();
                    // 绝不能设 ReadFully=true：那样 MixingSampleProvider 会把已结束的输入当静音继续填满，
                    // 永不返回 0，落盘循环会一直写到 "WAV file too large"。默认false 才能在所有轨读完时结束。
                    var mixer = new MixingSampleProvider(providers);
                    WriteProvider(mixer, _outputMixedFileName, _selectedFormat);
                }

                _logms.LogMessage(
                    $"录音文件已保存: {_outputMixedFileName}" +
                    (attachedTracks > 0 ? "" : "（本次仅包含麦克风(本端)声音）"),
                    _softwareName);
            }
            finally
            {
                foreach (var reader in readers) reader.Dispose();
            }
        }

        /// <summary>按「保留独立录音文件」配置决定是转码留存各轨，还是清理临时轨</summary>
        private void FinishTracks(List<SystemSoundTrack> systemTracks, bool hasMicrophone)
        {
            if (GetBoolSetting("保留独立录音文件", false))
            {
                PreserveTrackFiles(systemTracks, hasMicrophone);
                return;
            }

            DeleteTempTracks();
        }

        /// <summary>把各条临时 WAV 转成用户选择的格式保留下来，随后删除临时文件</summary>
        private void PreserveTrackFiles(List<SystemSoundTrack> systemTracks, bool hasMicrophone)
        {
            var kept = new List<string>();

            if (hasMicrophone && HasAudio(_tempMicrophonePath))
            {
                using var reader = new WaveFileReader(_tempMicrophonePath);
                WriteProvider(reader.ToSampleProvider(), _outputMicrophoneFileName, _selectedFormat);
                kept.Add(Path.GetFileName(_outputMicrophoneFileName));
            }

            foreach (var track in systemTracks)
            {
                if (!HasAudio(track.TempPath)) continue;
                using var reader = new WaveFileReader(track.TempPath);
                WriteProvider(reader.ToSampleProvider(), track.FinalPath, _selectedFormat);
                kept.Add(Path.GetFileName(track.FinalPath));
            }

            DeleteTempTracks();
            _logms.LogMessage($"已保留独立录音文件: {string.Join(", ", kept)}", _softwareName);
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

        private void DeleteTempTracks()
        {
            DeleteFileSafe(_tempMicrophonePath);
            foreach (var track in _systemTracks) DeleteFileSafe(track.TempPath);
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

        private static string ExtOf(AudioFormat format) => format == AudioFormat.MP3 ? "mp3" : "wav";

        /// <summary>
        /// 只有用户显式打开"强制使用固定录音格式"时才覆盖端点混音格式。
        /// 老配置里的 音频采样率=48000 / 声道数=2 默认不再生效，避免继续踩蓝牙端点。
        /// 读配置失败绝不能让录音起不来：任何异常都退回"跟随设备混音格式"。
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

        private static int GetIntSetting(string key, int defaultValue)
        {
            try
            {
                string raw = ConfigurationHelper.GetSetting(key);
                return int.TryParse(raw, out int value) && value > 0 ? value : defaultValue;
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

        /// <summary>输出运行环境；全量端点表在端点多的机器上要几秒，只在 Debug 等级下输出</summary>
        private void LogRunEnvironment()
        {
            try
            {
                string? version = Assembly.GetExecutingAssembly().GetName().Version?.ToString();
                _logms.LogDetail(
                    $"运行环境: 系统={RuntimeInformation.OSDescription}, 64位={Environment.Is64BitOperatingSystem}, 运行时=.NET {Environment.Version}, 程序版本={version ?? "未知"}, 管理员={IsRunningAsAdministrator()}",
                    _softwareName);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"获取运行环境信息失败: {ex.Message}", _softwareName);
            }

            try
            {
                // 只有 Debug 等级才真的枚举全部端点：这台机器实测有 51 个端点，枚举要 3 秒左右，
                // 按 Info 每次录音都跑一遍会白白拖慢启动
                if (!_logms.IsDebugEnabled) return;
                foreach (var info in AudioDeviceScanner.SnapshotAll())
                    _logms.LogDebug($"音频设备: {info}", _softwareName);
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"枚举音频设备失败(不影响录音): {ex.Message}", _softwareName);
            }
        }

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
