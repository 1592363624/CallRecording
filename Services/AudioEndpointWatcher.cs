using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace CallRecording.Services;

public enum EndpointChangeKind
{
    DefaultChanged,
    DeviceAdded,
    DeviceRemoved,
    DeviceStateChanged,
    PropertyValueChanged
}

/// <summary>
/// 一次音频端点变化。字段全是普通值：回调来自系统的 COM 工作线程，
/// 不能把 MMDevice 这类 COM 对象带出回调作用域。
/// </summary>
public sealed class AudioEndpointChange
{
    public EndpointChangeKind Kind;
    public string DeviceId = "";
    public string DeviceName = "";
    public DataFlow Flow = DataFlow.Render;
    public Role Role = Role.Multimedia;
    public DeviceState State = DeviceState.Active;
    /// <summary>该端点实例路径（BTHENUM/BTHHFENUM 等），用于判断是不是蓝牙</summary>
    public string InstancePath = "";

    public bool IsBluetooth => AudioEndpointInfo.IsBluetoothPath(InstancePath);

    public string KindName => Kind switch
    {
        EndpointChangeKind.DefaultChanged => "默认设备变更",
        EndpointChangeKind.DeviceAdded => "设备上线",
        EndpointChangeKind.DeviceRemoved => "设备移除",
        EndpointChangeKind.DeviceStateChanged => "设备状态变更",
        _ => "设备属性变更"
    };

    public string FlowName => Flow == DataFlow.Render ? "播放" : "录制";

    public override string ToString() => Kind switch
    {
        EndpointChangeKind.DefaultChanged =>
            $"{KindName}: [{FlowName}/{Role}] → {DeviceName}({DeviceId}){(IsBluetooth ? " [蓝牙]" : "")}",
        EndpointChangeKind.DeviceStateChanged =>
            $"{KindName}: {DeviceName} 状态={State}{(IsBluetooth ? " [蓝牙]" : "")} ({DeviceId})",
        _ => $"{KindName}: {DeviceName} ({DeviceId}){(IsBluetooth ? " [蓝牙]" : "")}"
    };
}

/// <summary>
/// 音频端点变化监听。
///
/// 为什么必须有这一路：蓝牙多点(手机+PC)回切时，Windows 会把免提端点销毁再重建，
/// 端点 ID 变了、默认设备被系统改指到别处，甚至短暂地"没有任何默认录制设备"
/// （实测截图里那次 0x80070490 找不到元素 就是这么来的）。
/// 之前整个工程只在录音那一刻查一次默认设备，事件全丢，所以既不能自动恢复，
/// 日志里也看不到"到底是哪一步把端点拆了"。
///
/// 注意：回调线程是 COM 工作线程(MTA)，不是 UI 线程。订阅方要创建/释放采集对象
/// 必须自己切回 STA/UI 线程（见 <see cref="RecordingService"/>）。
/// </summary>
public sealed class AudioEndpointWatcher : IDisposable
{
    private readonly object _sync = new();
    private readonly NotificationClient _client;
    private MMDeviceEnumerator? _enumerator;
    private bool _disposed;

    /// <summary>是否记录属性变更事件（音量条拖动时会非常密集，默认关闭）</summary>
    public bool LogPropertyChanges { get; set; }

    /// <summary>端点变化事件；回调线程触发，订阅方自行切线程</summary>
    public event Action<AudioEndpointChange>? Changed;

    public AudioEndpointWatcher()
    {
        _client = new NotificationClient(this);
        Register();
    }

    private void Register()
    {
        lock (_sync)
        {
            RegisterLocked();
        }
    }

    /// <summary>
    /// 补注册。启动瞬间音频服务可能还没就绪，RegisterEndpointNotificationCallback 会失败；
    /// 宿主在每次开录前再试一次，避免本次运行整段都收不到端点事件、无法自动恢复。
    /// </summary>
    public bool EnsureRegistered()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (_enumerator != null) return true;
            RegisterLocked();
            return _enumerator != null;
        }
    }

    private void RegisterLocked()
    {
        if (_disposed) return;
        try
        {
            _enumerator = new MMDeviceEnumerator();
            // 返回值是 HRESULT，0 才算注册成功；不检查会静默失去全部事件
            int hr = _enumerator.RegisterEndpointNotificationCallback(_client);
            if (hr != 0)
            {
                _enumerator.Dispose();
                _enumerator = null;
            }
        }
        catch
        {
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    /// <summary>注册是否生效；false 说明这次运行拿不到端点事件，日志里要能看出来</summary>
    public bool IsRegistered
    {
        get
        {
            lock (_sync) return _enumerator != null;
        }
    }

    internal void Raise(AudioEndpointChange change)
    {
        try
        {
            Changed?.Invoke(change);
        }
        catch
        {
            // 订阅方异常绝不能影响分发线程
        }
    }

    /// <summary>
    /// 端点事件的分发队列。以前 NotificationClient 的每个回调都**在 COM 回调线程上**同步做
    /// Resolve（新开一个 MMDeviceEnumerator、读属性、可能激活一次 IAudioClient），
    /// 而蓝牙 A2DP↔免提 回切的那一瞬间是一串密集事件（多次 DeviceStateChanged + Removed + Added + 两个角色的
    /// DefaultChanged），设备正在重建时这些读取既慢又可能抛——全压在回调线程上，
    /// 最坏情况是我们自己把后面的事件挤掉/拖慢，正好错过"端点回来了"那一条。
    /// 现在回调只做入队（O(1)），解析和订阅方调用都走这一条自己的线程，顺序保持 FIFO，
    /// 队列满则丢弃并计数（宁可少一条诊断信息，也不许把事件线程堵住）。
    /// </summary>
    private readonly System.Collections.Concurrent.BlockingCollection<AudioEndpointChange> _queue =
        new(System.Math.Max(64, QueueCapacitySetting()));

    private System.Threading.Thread? _dispatchThread;
    private readonly object _dispatchSync = new();
    private volatile bool _dispatchStopped;

    /// <summary>入队成功过的事件数（自检用：和 Dispatched 对比就知道有没有积压或丢弃）</summary>
    public int EnqueuedEvents => System.Threading.Interlocked.CompareExchange(ref _enqueued, 0, 0);
    private int _enqueued;

    /// <summary>已经派发给订阅方的事件数</summary>
    public int DispatchedEvents => System.Threading.Interlocked.CompareExchange(ref _dispatched, 0, 0);
    private int _dispatched;

    /// <summary>因为队列满被丢掉的事件数（现场只该在日志里看到它非零，绝不该靠它工作）</summary>
    public int DroppedEvents => System.Threading.Interlocked.CompareExchange(ref _dropped, 0, 0);
    private int _dropped;

    /// <summary>
    /// 分发线程"不再工作"：要么它跑完退出过，要么这次运行压根没投递过事件、线程从没起起来过。
    /// 以前这里只回 _dispatchStopped —— 而线程是第一次入队时才懒创建的，
    /// 于是一个安静的监听者 Dispose 之后会被自检读成"线程还在"（实测 SK-03 就是这样红的）。
    /// </summary>
    public bool DispatchStopped
    {
        get
        {
            if (_dispatchStopped) return true;
            lock (_dispatchSync) return _dispatchThread == null;
        }
    }

    private static int QueueCapacitySetting()
    {
        // 配置读失败不能拖垮注册：这里给固定上限即可
        return 2000;
    }

    /// <summary>回调只入队；解析与订阅都发生在自己的分发线程上</summary>
    internal void Enqueue(AudioEndpointChange change)
    {
        try
        {
            EnsureDispatchThread();
            if (!_queue.TryAdd(change))
            {
                System.Threading.Interlocked.Increment(ref _dropped);
                return;
            }

            System.Threading.Interlocked.Increment(ref _enqueued);
        }
        catch (Exception)
        {
            // 正在 Dispose（队列已完成添加 / 已释放）：这条事件只能放弃，
            // 但绝不能从 COM 回调线程抛出——那会让系统认为这个通知客户端坏了
            System.Threading.Interlocked.Increment(ref _dropped);
        }
    }

    private void EnsureDispatchThread()
    {
        if (_dispatchThread != null) return;
        lock (_dispatchSync)
        {
            if (_dispatchThread != null || _disposed) return;
            var t = new System.Threading.Thread(DispatchLoop)
            {
                IsBackground = true,
                Name = "cr-endpoint-dispatch"
            };
            _dispatchThread = t;
            t.Start();
        }
    }

    private void DispatchLoop()
    {
        try
        {
            foreach (var change in _queue.GetConsumingEnumerable())
            {
                if (_disposed) break;
                try
                {
                    // 设备增删/状态事件本身不带方向，解析时顺手把 DataFlow 读出来：
                    // 恢复逻辑要靠它区分"回来的是麦克风还是播放端点"，否则只能盲猜。
                    Resolve(change.DeviceId, out string name, out string path, out DataFlow? flow);
                    change.DeviceName = name;
                    change.InstancePath = path;
                    if (flow.HasValue && change.Kind != EndpointChangeKind.DefaultChanged)
                        change.Flow = flow.Value;
                    Raise(change);
                }
                catch
                {
                    // 单个事件解析失败只丢这一条，分发线程必须活着
                }
                finally
                {
                    System.Threading.Interlocked.Increment(ref _dispatched);
                }
            }
        }
        catch (Exception)
        {
            // 队列 CompleteAdding 后退出属正常；Dispose 里 _queue.Dispose() 也可能把
            // GetConsumingEnumerable 打断成 ObjectDisposedException。
            // 这条线程上任何异常都只能自己吞掉——后台线程上的未处理异常会直接带走整个进程。
        }
        finally
        {
            _dispatchStopped = true;
        }
    }

    /// <summary>把设备 ID 解析成可读名称+实例路径+方向；失败只留空字段，不抛</summary>
    public static void Resolve(string deviceId, out string name, out string instancePath, out DataFlow? flow)
    {
        name = "";
        instancePath = "";
        flow = null;
        if (string.IsNullOrEmpty(deviceId)) return;

        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(deviceId);
            if (device == null) return;
            name = Safe(() => device.FriendlyName);
            instancePath = AudioDeviceScanner.ReadInstancePath(device);
            // 设备已被移除时这里会抛，保持 null 即可：调用方会沿用事件自带的 Flow
            try { flow = device.DataFlow; } catch { flow = null; }
        }
        catch
        {
            // 设备正在被移除时 GetDevice 会失败，保留 ID 即可
        }
        finally
        {
            device?.Dispose();
            enumerator?.Dispose();
        }
    }

    private static string Safe(Func<string> reader)
    {
        try
        {
            return reader();
        }
        catch
        {
            return "";
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_enumerator != null) _enumerator.UnregisterEndpointNotificationCallback(_client);
            }
            catch
            {
            }

            _enumerator?.Dispose();
            _enumerator = null;
        }

        // 分发线程收工：先关闭入队，再给它一小段时间把队里已有的事件处理完。
        // 绝不无界 join —— 分发线程可能正卡在一次设备属性读取上，而 Dispose 常发生在界面退出路径上，
        // 抱着退出流程等一次设备读取等于把"停不下来"搬到退出阶段。
        try { _queue.CompleteAdding(); } catch { }

        System.Threading.Thread? dispatch;
        lock (_dispatchSync) { dispatch = _dispatchThread; }
        try { dispatch?.Join(500); } catch { }
        if (dispatch != null && dispatch.IsAlive)
        {
            // .NET 不允许强杀线程；它是后台线程，进程退出时自然带走。这里只做留痕，
            // 让自检能发现"有一次分发线程没排干净"。
            System.Threading.Interlocked.Increment(ref _dropped);
        }

        try { _queue.Dispose(); } catch { }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 必须持有强引用：CCW 一旦被 GC，系统就再也回调不进来了（表现为"事件莫名停止"）。
    /// </summary>
    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly WeakReference<AudioEndpointWatcher> _owner;

        public NotificationClient(AudioEndpointWatcher owner)
        {
            _owner = new WeakReference<AudioEndpointWatcher>(owner);
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            Emit(new AudioEndpointChange
            {
                Kind = EndpointChangeKind.DeviceStateChanged,
                DeviceId = deviceId ?? "",
                State = newState
            });
        }

        public void OnDeviceAdded(string pwstrDeviceId)
        {
            Emit(new AudioEndpointChange { Kind = EndpointChangeKind.DeviceAdded, DeviceId = pwstrDeviceId ?? "" });
        }

        public void OnDeviceRemoved(string deviceId)
        {
            Emit(new AudioEndpointChange { Kind = EndpointChangeKind.DeviceRemoved, DeviceId = deviceId ?? "" });
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            Emit(new AudioEndpointChange
            {
                Kind = EndpointChangeKind.DefaultChanged,
                Flow = flow,
                Role = role,
                DeviceId = defaultDeviceId ?? ""
            });
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            var owner = _owner.TryGetTarget(out var o) ? o : null;
            if (owner == null || !owner.LogPropertyChanges) return;
            Emit(new AudioEndpointChange
            {
                Kind = EndpointChangeKind.PropertyValueChanged,
                DeviceId = pwstrDeviceId ?? ""
            });
        }

        private void Emit(AudioEndpointChange change)
        {
            var owner = _owner.TryGetTarget(out var o) ? o : null;
            if (owner == null) return;

            // 回调线程上只做一件事：入队。解析设备名要新开枚举器、读属性，
            // 端点正在重建时既慢又可能抛，压在回调线程上会把后续事件拖慢甚至挤掉
            // ——最要紧的"端点回来了"那一条往往就在这一串里。
            owner.Enqueue(change);
        }
    }
}
