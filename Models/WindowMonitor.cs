using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using CallRecording.Interop;
using CallRecording.Models;
using NLog;

namespace CallRecording.Services
{
    /// <summary>
    /// 窗口监控服务，用于检测目标软件（微信/QQ等）的语音通话窗口
    /// </summary>
    public class WindowMonitor : IDisposable
    {
        private readonly Logms _logms;
        private static readonly Logger logger = LogManager.GetCurrentClassLogger();

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject,
            int idChild, uint dwEventThread, uint dwmsEventTime);

        private WinEventDelegate procDelegate;

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        public static int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount)
            => NativeMethods.GetClassName(hWnd, lpClassName, nMaxCount);

        public static uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId)
            => NativeMethods.GetWindowThreadProcessId(hWnd, out lpdwProcessId);

        const uint EVENT_OBJECT_CREATE = 0x8000;
        const uint EVENT_OBJECT_DESTROY = 0x8001;
        const uint EVENT_OBJECT_SHOW = 0x8002;
        const uint EVENT_OBJECT_HIDE = 0x8003;
        const uint WINEVENT_OUTOFCONTEXT = 0;
        const int OBJID_WINDOW = 0;
        const int CHILDID_SELF = -4; // 0xFFFFFFF0

        private IntPtr hWinEventHook;

        public List<string> TargetClassNames { get; set; }
        public List<string> TargetProcessNames { get; set; }
        public List<string> TargetTitles { get; set; }

        public event EventHandler<IntPtr> WindowCreated;
        public event EventHandler<IntPtr> WindowDestroyed;

        private readonly ConcurrentQueue<WindowEventInfo> _eventQueue = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _workerTask;

        /// <summary>
        /// 事件到达信号。旧实现用 Thread.Sleep(10) 轮询队列，空闲时每秒唤醒 100 次；
        /// 现在没有事件就阻塞等待，事件到达立刻唤醒。
        /// </summary>
        private readonly SemaphoreSlim _eventSignal = new(0, int.MaxValue);

        public WindowMonitor(List<string> targetClassNames, List<string> targetProcessNames,
            List<string>? targetTitles = null)
        {
            TargetClassNames = targetClassNames ?? new List<string>();
            TargetProcessNames = targetProcessNames ?? new List<string>();
            TargetTitles = targetTitles ?? new List<string>();

            procDelegate = new WinEventDelegate(WinEventProc);
            hWinEventHook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE, IntPtr.Zero, procDelegate, 0, 0,
                WINEVENT_OUTOFCONTEXT);

            _logms = new Logms();

            _workerTask = Task.Run(EventWorkerLoop, _cts.Token);
        }

        public void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild,
            uint dwEventThread, uint dwmsEventTime)
        {
            // 忽略非窗口对象
            if (idObject != OBJID_WINDOW && idObject != CHILDID_SELF) return;

            // 入队并唤醒工作线程；Dispose 后回调可能还会来一次，释放已释放的信号量不能抛出到系统回调线程
            _eventQueue.Enqueue(new WindowEventInfo(hwnd, eventType));
            try
            {
                _eventSignal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private readonly ConcurrentDictionary<IntPtr, DateTime> _lastEventTimes = new();

        // 已经认作"通话窗口"的句柄 -> 还能读到信息时记下的描述。
        // 进程整个退出时窗口信息再也读不出来，只能靠这张表认出"刚消失的正是我们一直在录的那个窗口"。
        private readonly ConcurrentDictionary<IntPtr, string> _matchedWindows = new();
        /// <summary>同一窗口重复事件的防抖间隔，按配置「窗口事件防抖毫秒」实时读取（默认 2000ms）</summary>
        private static TimeSpan DebounceInterval()
        {
            try
            {
                string raw = MySharedProject.Model.ConfigurationHelper.GetSetting("窗口事件防抖毫秒");
                return TimeSpan.FromMilliseconds(int.TryParse(raw, out int ms) && ms >= 0 ? ms : 2000);
            }
            catch
            {
                return TimeSpan.FromMilliseconds(2000);
            }
        }

        /// <summary>
        /// 是否把窗口标题写入日志。窗口标题经常包含聊天对象、文档名等隐私信息，
        /// 默认只记录进程名/类名；排查窗口识别问题时可在配置里临时打开「日志记录窗口标题」。
        /// </summary>
        private static bool ShouldLogWindowTitles()
        {
            try
            {
                string raw = MySharedProject.Model.ConfigurationHelper.GetSetting("日志记录窗口标题");
                return bool.TryParse(raw, out bool enabled) && enabled;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按配置决定是否脱敏窗口标题</summary>
        public static string SafeTitle(string? title)
        {
            if (string.IsNullOrEmpty(title)) return string.Empty;
            return ShouldLogWindowTitles() ? title : "<已脱敏>";
        }

        // PID 缓存：PID -> (ProcessName, ExpireTime)
        private readonly ConcurrentDictionary<uint, (string Name, DateTime ExpireTime)> _processCache = new();
        private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

        /// <summary>
        /// 逐个回调当前可见的顶层窗口，返回 false 提前结束枚举。
        /// 只负责"枚举 + 可见性"这一层，规则级判断（含大小校准）留给上层，避免两套匹配规则。
        /// </summary>
        public void ForEachVisibleTopWindow(Func<IntPtr, bool> visit)
        {
            if (visit == null) return;
            try
            {
                NativeMethods.EnumWindows((hwnd, _) =>
                {
                    try
                    {
                        if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                        return visit(hwnd);
                    }
                    catch
                    {
                        return true;
                    }
                }, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "枚举现有可见顶层窗口失败");
            }
        }

        /// <summary>
        /// 真正被服务层"认作通话窗口"的句柄（钩子那条粗匹配命中不等于认可：
        /// 尺寸校验、自家窗口、QQ 标题这些都会否掉）。
        /// 这张表只用来回答"还有没有一个我们认过的通话窗口活着"，
        /// 也就是"要不要别停录 / 看门狗要不要继续等"。
        /// 之前它借用的是上面那张粗匹配表：微信主窗口的类名 Qt51514QWindowIcon、标题含"微信"，
        /// 只要用户配置里有这么一条宽松规则，主窗口就一直在表里、一直"活着"，
        /// 于是通话窗口隐藏后助手判定"还有别的通话窗口"而拒绝停录，看门狗也被同一个句柄压住不动 ——
        /// 录音永不停止、麦克风一直被本进程占着，而 ✕ 只是隐藏到托盘："关掉重开也不解决"。
        /// </summary>
        private readonly ConcurrentDictionary<IntPtr, string> _acceptedCallWindows = new();

        /// <summary>服务层认可一个通话窗口（开始/继续为它录音）时登记</summary>
        public void TrackAcceptedCallWindow(IntPtr hwnd, string description)
        {
            if (hwnd == IntPtr.Zero) return;
            _acceptedCallWindows[hwnd] = description ?? "";
            // 同时进入“可上报销毁”的表：CREATE/SHOW 阶段不再把每个候选窗口都记进来，
            // 否则开启全量扫描时，任意窗口关闭都会触发一次停止录音。
            _matchedWindows[hwnd] = description ?? "";
            _lastEventTimes[hwnd] = DateTime.UtcNow;
            // 记"第一次被认可于哪一刻"，且只允许往更早走：
            // 微信主窗口在通话中途被用户点到前台时会再次上报 SHOW、再次走认可，
            // 若时刻被刷新，它就又拿到"比这一通的通话窗口更晚"的资格，否决权原地复活。
            var now = DateTime.UtcNow;
            _acceptedSince.AddOrUpdate(hwnd, now, (_, old) => old < now ? old : now);
        }

        /// <summary>
        /// 这张表里每个窗口"第一次被认可于哪一刻"（UTC，不受夏令时回拨影响）。
        /// 停录否决权要用它做基准：只有和这一通的通话窗口同一时刻或更晚被认可的窗口，
        /// 才算"这一通电话还有别的窗口活着"。
        /// 撤销认可时故意不删这里的时间戳 —— 服务层是先摘表、再问"这一通结束了没有"，
        /// 那个刚结束的窗口自己的认可时刻正是基准，删了就拿不到了。
        /// </summary>
        private readonly ConcurrentDictionary<IntPtr, DateTime> _acceptedSince = new();

        /// <summary>该窗口第一次被认可的时刻；表里没有则返回 null</summary>
        public DateTime? AcceptedAt(IntPtr hwnd)
        {
            return _acceptedSince.TryGetValue(hwnd, out var t) ? t : null;
        }

        /// <summary>撤销一个已认可的通话窗口（通话结束、窗口消失、或交接时发现它已经没了）</summary>
        public void UntrackAcceptedCallWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            _acceptedCallWindows.TryRemove(hwnd, out _);
        }

        public List<KeyValuePair<IntPtr, string>> SnapshotAcceptedCallWindows()
        {
            return _acceptedCallWindows.ToList();
        }

        /// <summary>是否还有一个"我们认过的"通话窗口活着。只有它才允许阻止停录。</summary>
        public bool AnyAcceptedCallWindowAlive()
        {
            return PruneInvisibleAcceptedWindows().Count > 0;
        }

        /// <summary>
        /// 把"还在但已经看不见"的已认可通话窗口从表里摘掉，返回摘掉的那些（给调用方记日志）。
        /// 为什么可见性才算活着：钩子里 EVENT_OBJECT_HIDE 本来就是结束信号，而隐藏中的窗口
        /// IsWindow 依然为真。只靠存在性判断时，只要这个窗口的 HIDE 事件丢了
        /// （监控配置重建换实例、事件队列溢出、微信只藏不销毁），它就会永远卡在表里
        /// 挡住每一次挂断的停录 —— 录音永不停止、麦克风一直被本进程占着，
        /// 用户看到的正是"助手和微信冲突、关掉重开也不解决"。
        /// 少收一段的代价远小于停不下来：这一条和看门狗注释里用的是同一个取舍。
        /// </summary>
        public List<KeyValuePair<IntPtr, string>> PruneInvisibleAcceptedWindows()
        {
            var alive = new List<KeyValuePair<IntPtr, string>>();
            foreach (var kv in _acceptedCallWindows)
            {
                if (WindowIsVisible(kv.Key))
                {
                    alive.Add(kv);
                    continue;
                }

                _acceptedCallWindows.TryRemove(kv.Key, out _);
                // 表项可能已经被正常结束路径摘掉了，这里只统计真的被"看不见"这条规则摘掉的那些
                if (WindowStillExists(kv.Key)) RemovedInvisibleWindows++;
            }

            return alive;
        }

        /// <summary>被"窗口看不见"这条规则摘掉的已认可通话窗口计数（自检和用例用它确认这条规则真的在生效）</summary>
        public int RemovedInvisibleWindows;

        /// <summary>
        /// 因为"比这一通的通话窗口更早被认可"而失去否决权的窗口计数（用例用它确认这条规则真的在生效）。
        /// </summary>
        public int SkippedPreBaselineVetoes;

        /// <summary>
        /// 可见性清理之后，再按"认可时刻"筛一遍：早于 baseline 被认可的窗口不再算"这一通电话还在"。
        /// baseline 为 null 时行为完全等同 PruneInvisibleAcceptedWindows（旧行为）。
        /// 为什么要这一条：用户配置里有一条宽松规则（WeChat / Qt51514QWindowIcon / 标题含"微信" /
        /// 不勾「启用大小检测」），它命中的其实是微信主窗口。主窗口全天可见、从不销毁，
        /// 一旦被认可进表就能永远否决停录，录音不收尾、麦克风一直被本进程占着 ——
        /// 而 ✕ 只是隐藏到托盘，所以"关掉重开也不解决"。少一次否决的代价（可能少录后半段）
        /// 远小于停不下来的代价，这和上面可见性那条用的是同一个取舍。
        /// </summary>
        public List<KeyValuePair<IntPtr, string>> VisibleAcceptedWindowsSince(DateTime? baseline)
        {
            var all = PruneInvisibleAcceptedWindows();
            if (baseline == null) return all;

            var kept = new List<KeyValuePair<IntPtr, string>>();
            foreach (var kv in all)
            {
                if (_acceptedSince.TryGetValue(kv.Key, out var since) && since < baseline.Value)
                {
                    SkippedPreBaselineVetoes++;
                    continue;   // 不否决，但也不从表里删：它下一通电话还可能被正常认可
                }

                kept.Add(kv);
            }

            return kept;
        }

        /// <summary>按否决基准筛完之后，还有没有活着的已认可通话窗口</summary>
        public bool AnyAcceptedCallWindowAliveSince(DateTime? baseline)
        {
            return VisibleAcceptedWindowsSince(baseline).Count > 0;
        }

        /// <summary>
        /// 让补扫出来的窗口也进"已认作通话窗口"这张表。
        /// 不登记的话，窗口消失时钩子只看到一个"从没认识过的句柄"，销毁事件不会上报，
        /// 录音就一直停不下来（实测临时 wav 一路涨到 8MB 直到进程被杀）。
        /// </summary>
        public void TrackExistingWindow(IntPtr hwnd, string description)
        {
            if (hwnd == IntPtr.Zero) return;
            _matchedWindows[hwnd] = description ?? "";
            _lastEventTimes[hwnd] = DateTime.UtcNow;
        }

        /// <summary>撤销登记（交接时发现窗口其实已经没了要用它，别把死句柄留在表里）</summary>
        public void UntrackWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            _matchedWindows.TryRemove(hwnd, out _);
        }

        /// <summary>
        /// 当前"已认作通话窗口"的快照。监控配置重建时会换成一个新的 WindowMonitor 实例，
        /// 那张表是实例级的 —— 不做交接，正在录音的那个窗口就变成"从没认识过的句柄"。
        /// </summary>
        public List<KeyValuePair<IntPtr, string>> SnapshotTrackedWindows()
        {
            return _matchedWindows.ToList();
        }

        /// <summary>
        /// 表里是否还有一个活着的通话窗口。看门狗用它区分两种情况：
        /// "通话窗口换了一个新句柄"（通话还在，别停）和"通话窗口真的没了"（该收尾了）。
        /// </summary>
        public bool AnyTrackedWindowAlive()
        {
            foreach (var kv in _matchedWindows)
            {
                if (WindowStillExists(kv.Key)) return true;
            }

            return false;
        }

        /// <summary>
        /// 句柄现在是否还是一个"看得见"的窗口。隐藏中的窗口 IsWindow 仍为真（最小化仍算可见，
        /// 所以通话窗口被最小化不会被误判成结束）。
        /// </summary>
        public static bool WindowIsVisible(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                return NativeMethods.IsWindowVisible(hwnd) && NativeMethods.IsWindow(hwnd);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>句柄现在是否还是一个真实存在的窗口（跨进程可用，交接旧表时用来筛掉已经消失的窗口）</summary>
        public static bool WindowStillExists(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                return NativeMethods.IsWindow(hwnd);
            }
            catch
            {
                return false;
            }
        }

        private void EventWorkerLoop()
        {
            DateTime lastCleanupTime = DateTime.UtcNow;

            while (!_cts.Token.IsCancellationRequested)
            {
                // 定期清理过期缓存 (每分钟)
                if ((DateTime.UtcNow - lastCleanupTime).TotalMinutes > 1)
                {
                    CleanupCache();
                    lastCleanupTime = DateTime.UtcNow;
                }

                while (_eventQueue.TryDequeue(out var evt))
                {
                    try
                    {
                        GetWindowThreadProcessId(evt.Hwnd, out uint pid);
                        string? processName = GetProcessName(pid);

                        if (string.IsNullOrEmpty(processName))
                        {
                            // 进程已经没了，窗口信息也就全读不到了。但这恰恰是"通话软件崩了/被强杀"
                            // 的时刻——不认的话录音会一直挂着：托盘常闪、是否正在录音卡在 true、
                            // 临时文件一直涨到磁盘满。已经认过的窗口再次消失，就按结束处理。
                            if ((evt.EventType == EVENT_OBJECT_DESTROY || evt.EventType == EVENT_OBJECT_HIDE)
                                && _matchedWindows.TryRemove(evt.Hwnd, out string? goneTitle))
                            {
                                logger.Info($"窗口销毁(进程已退出): {SafeTitle(goneTitle)}");
                                RaiseDestroyed(evt.Hwnd);
                            }

                            continue;
                        }

                        StringBuilder className = new StringBuilder(256);
                        GetClassName(evt.Hwnd, className, className.Capacity);
                        // 获取窗口标题
                        string windowTitle = WindowInfo.GetWindowTitle(evt.Hwnd);

                        // 窗口正在消失时，类名和标题经常已经读不到了（进程被强杀、窗口先于消息销毁）。
                        // 结束事件不能因为"信息不全"就被下面那道无效窗口检查吃掉——
                        // 那会让录音永远停不下来：托盘常闪、是否正在录音卡在 true、临时文件一直涨。
                        bool gone = evt.EventType == EVENT_OBJECT_DESTROY || evt.EventType == EVENT_OBJECT_HIDE;
                        if (gone && _matchedWindows.TryRemove(evt.Hwnd, out string? knownTitle))
                        {
                            logger.Info($"窗口销毁: {processName}, {SafeTitle(windowTitle)} ({SafeTitle(knownTitle)})");
                            RaiseDestroyed(evt.Hwnd);
                            continue;
                        }

                        // 系统级窗口事件非常密集（拖动、弹窗、输入法候选框都会触发），
                        // 默认只写 Debug；原先按 Info 记录每个窗口的标题，日志量大的同时也收集了不必要的隐私信息。
                        logger.Debug($"窗口事件: {processName}, {className}, 标题={SafeTitle(windowTitle)}");

                        // 验证获取的窗口信息
                        string classNameStr = className.ToString().Trim();
                        string processNameStr = processName.Trim();
                        string windowTitleStr = windowTitle.Trim();

                        // 跳过无效窗口
                        if (string.IsNullOrEmpty(classNameStr) || string.IsNullOrEmpty(processNameStr))
                            continue;

                        // 排除软件自身窗口
                        if (windowTitleStr.Contains("通话录音助手"))
                            continue;

                        bool titleMatch = TargetTitles.Count == 0 || TargetTitles.Exists(t =>
                            !string.IsNullOrEmpty(t) && windowTitleStr.Contains(t));
                        bool classMatch = TargetClassNames.Count == 0 || TargetClassNames.Exists(c =>
                            !string.IsNullOrEmpty(c) && classNameStr.Contains(c));
                        bool processMatch = TargetProcessNames.Count == 0 || TargetProcessNames.Exists(p =>
                            !string.IsNullOrEmpty(p) && processNameStr.Contains(p));
                        if (!classMatch || !processMatch || !titleMatch)
                            continue;

                        // 防抖只该挡住"我们已经认着这个窗口，它还在反复报事件"。
                        // 原来的写法不分情况：HIDE 会把窗口从表里摘掉，紧跟在 2 秒内的 SHOW 又被这道防抖
                        // 整条丢掉 —— 既不重新登记也不上报创建，于是这个通话窗口变成"从没认识过的句柄"；
                        // 等它最后销毁时（那时候类名/标题往往已经读不到）结束事件也报不出来，
                        // 录音就停不下来：托盘常闪、临时文件一直涨、麦克风被本进程占着。
                        // 表里没有这个窗口时一律继续往下走（该登记就登记、该上报就上报）。
                        var now = DateTime.UtcNow;
                        bool alreadyTracked = _matchedWindows.ContainsKey(evt.Hwnd);
                        if (alreadyTracked)
                        {
                            if (_lastEventTimes.TryGetValue(evt.Hwnd, out var lastTime)
                                && (now - lastTime) < DebounceInterval())
                            {
                                continue; // 忽略短时间重复事件
                            }
                        }

                        _lastEventTimes[evt.Hwnd] = now;

                        // 在 UI 线程安全触发事件
                        Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (evt.EventType == EVENT_OBJECT_CREATE || evt.EventType == EVENT_OBJECT_SHOW)
                            {
                                // 这里只上报候选窗口，是否“认作通话窗口”由服务层决定；
                                // 不能在钩子层就把每个候选写进 _matchedWindows，否则全量扫描模式下
                                // 任意窗口关闭都会被当成通话结束。
                                logger.Debug($"窗口创建: {processName}, {SafeTitle(windowTitle)}");
                                WindowCreated?.Invoke(this, evt.Hwnd);
                            }
                            else if (evt.EventType == EVENT_OBJECT_DESTROY || evt.EventType == EVENT_OBJECT_HIDE)
                            {
                                // 没在 _matchedWindows 里的窗口从未被服务层认可过（例如快速弹出的
                                // 输入法候选框），它的关闭绝不能触发“通话结束”收尾。
                                logger.Debug($"未跟踪窗口销毁: {processName}, {SafeTitle(windowTitle)}");
                            }
                        });
                    }
                    catch (ArgumentException)
                    {
                        // 进程可能已退出，忽略
                    }
                    catch (Exception ex)
                    {
                        logger.Error($"处理窗口事件异常: {ex.Message}");
                        _logms.LogMessage($"处理窗口事件异常: {ex.Message}", "系统");
                    }
                }

                // 没有新事件时阻塞等待（最多 500ms 醒一次做缓存清理），不再 10ms 空转
                try
                {
                    _eventSignal.Wait(500, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        /// <summary>窗口消失（包括所属进程整个退出的情况）时，把结束事件送回 UI 线程</summary>
        private void RaiseDestroyed(IntPtr hwnd)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            dispatcher.InvokeAsync(() => WindowDestroyed?.Invoke(this, hwnd));
        }

        private string? GetProcessName(uint pid)
        {
            var now = DateTime.UtcNow;
            if (_processCache.TryGetValue(pid, out var cached) && cached.ExpireTime > now)
            {
                return cached.Name;
            }

            try
            {
                var process = Process.GetProcessById((int)pid);
                var name = process.ProcessName;
                _processCache[pid] = (name, now.Add(_cacheDuration));
                return name;
            }
            catch
            {
                return null;
            }
        }

        private void CleanupCache()
        {
            var now = DateTime.UtcNow;

            // 清理 _lastEventTimes
            foreach (var key in _lastEventTimes.Keys)
            {
                if (_lastEventTimes.TryGetValue(key, out var time))
                {
                    if ((now - time).TotalMinutes > 5) // 5分钟无事件则移除
                        _lastEventTimes.TryRemove(key, out _);
                }
            }

            // 清理 PID 缓存
            foreach (var key in _processCache.Keys)
            {
                if (_processCache.TryGetValue(key, out var item))
                {
                    if (item.ExpireTime < now)
                        _processCache.TryRemove(key, out _);
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _workerTask.Wait(1000);
            }
            catch
            {
            }

            _cts.Dispose();
            _eventSignal.Dispose();
            UnhookWinEvent(hWinEventHook);
        }
    }

    public class WindowEventInfo
    {
        public IntPtr Hwnd { get; }
        public uint EventType { get; }

        public WindowEventInfo(IntPtr hwnd, uint eventType)
        {
            Hwnd = hwnd;
            EventType = eventType;
        }
    }
}