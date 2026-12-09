using System.Diagnostics;
using System.Text;
using System.Windows;
using CallRecording.Interop;
using CallRecording.Models;
using MySharedProject;
using MySharedProject.Model;
using NLog;

namespace CallRecording.Services;

public class WindowMonitorService : IDisposable
{
    private static readonly Logger logger = LogManager.GetCurrentClassLogger();
    private readonly Logms _logms;
    private WindowMonitor? _windowMonitor;
    private bool _disposed = false;

    /// <summary>
    /// 当前生效的监控窗口列表。变更后调用 <see cref="Reinitialize"/> 重建底层 hook。
    /// 每项的 ProcessName / ClassName / Title 支持 '|' 分隔多个候选项，匹配时使用 Contains 模糊匹配。
    /// </summary>
    private List<MonitoredWindow> _monitoredWindows = new();

    /// <summary>
    /// 是否启用了旧版字面量预筛选无法表达的规则（正则/进程路径/尺寸范围）。
    /// 存在这类规则时，底层钩子不能再按字面量表粗筛，否则会漏掉只靠正则命中的窗口。
    /// </summary>
    private bool _rulesNeedFullScan;

    public event EventHandler<IntPtr> WindowCreated;
    public event EventHandler<IntPtr> WindowDestroyed;

    public WindowMonitorService(Logms logms, IEnumerable<MonitoredWindow> initialWindows)
    {
        _logms = logms;
        _monitoredWindows = initialWindows?.ToList() ?? new List<MonitoredWindow>();
        InitializeWindowMonitor();
    }

    /// <summary>
    /// 整体替换监控窗口配置并重建监听。
    /// </summary>
    public void UpdateMonitoredWindows(IEnumerable<MonitoredWindow> windows)
    {
        _monitoredWindows = windows?.ToList() ?? new List<MonitoredWindow>();
        Reinitialize();
    }

    private void InitializeWindowMonitor()
    {
        // 把 MonitoredWindow 列表按字段展平，传给底层 WindowMonitor 做 Contains 模糊匹配。
        // 空字符串会自动被底层忽略，因此未填写的字段不会误命中。
        var classNames = _monitoredWindows
            .SelectMany(w => SplitAndTrim(w.ClassName))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .ToList();
        var processNames = _monitoredWindows
            .SelectMany(w => SplitAndTrim(w.ProcessName))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .ToList();
        var titles = _monitoredWindows
            .SelectMany(w => SplitAndTrim(w.Title))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct()
            .ToList();

        // 高级规则（正则/进程路径/尺寸范围）无法用字面量粗筛表达：
        // 只要存在一条，就让底层钩子把所有事件都送上来，由 WindowRuleMatcher 做唯一权威判定。
        _rulesNeedFullScan = _monitoredWindows.Any(WindowRuleMatcher.NeedsFullScan);
        if (_rulesNeedFullScan)
        {
            classNames.Clear();
            processNames.Clear();
            titles.Clear();
        }

        _windowMonitor = new WindowMonitor(classNames, processNames, titles);
        _windowMonitor.WindowCreated += OnWindowCreated;
        _windowMonitor.WindowDestroyed += OnWindowDestroyed;
    }

    private static IEnumerable<string> SplitAndTrim(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private void OnWindowCreated(object sender, IntPtr hwnd) => TryAcceptWindow(hwnd, requireCalibrated: false);

    /// <summary>
    /// 用一个窗口走完整的通话窗口判定。规则匹配统一交给 <see cref="WindowRuleMatcher"/>，
    /// 钩子路径与补扫路径共用同一份判定，避免两套规则逐渐分叉。
    /// requireCalibrated=true 用于"补扫启动前就存在的窗口"：只允许命中校准过尺寸的规则。
    /// 返回 true 表示已经抛出 WindowCreated。
    /// </summary>
    private bool TryAcceptWindow(IntPtr hwnd, bool requireCalibrated)
    {
        StringBuilder className = new StringBuilder(256);
        WindowMonitor.GetClassName(hwnd, className, className.Capacity);

        WindowMonitor.GetWindowThreadProcessId(hwnd, out uint processId);
        // 窗口的主人可能正好在这一步之前退出（CREATE 事件和真正处理之间隔着一次派发），
        // 而 GetProcessById 抛的是 ArgumentException。这段代码跑在 Dispatcher 回调里，抛出去就是
        // 整个程序的未处理异常；更要紧的是这个窗口的 CREATE 一辈子只来一次，
        // 崩在这里等于这一通电话再也不会自动录音。认不出是谁的窗口就安静地不当它是通话窗口。
        string processName;
        string processPath = "";
        bool needProcessPath = _rulesNeedFullScan
                               || _monitoredWindows.Any(w => !string.IsNullOrWhiteSpace(w.ProcessPath));
        try
        {
            using Process process = Process.GetProcessById((int)processId);
            processName = process.ProcessName;

            if (needProcessPath)
            {
                try
                {
                    processPath = process.MainModule?.FileName ?? "";
                }
                catch
                {
                    // 权限不足/进程已退出：进程路径规则不命中即可，不能影响其它规则
                    processPath = "";
                }
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logms?.LogWarning($"读取窗口所属进程失败，本次不认定为通话窗口: {ex.Message}", "系统");
            return false;
        }

        // 必须取指定窗口标题，不能用 MainWindowTitle（多窗口进程会取错）
        string title = WindowInfo.GetWindowTitle(hwnd);

        // 自家窗口：钩子路径原本就排除，补扫这条路径也必须排除，否则助手会把自己的主界面当通话窗口
        if (title.Contains("通话录音助手"))
        {
            return false;
        }

        int clientWidth = 0;
        int clientHeight = 0;
        bool hasClientSize = false;
        try
        {
            if (NativeMethods.GetClientRect(hwnd, out NativeMethods.RECT clientRect))
            {
                int width = clientRect.Right - clientRect.Left;
                int height = clientRect.Bottom - clientRect.Top;
                if (width > 0 && height > 0)
                {
                    // 自动调整竖屏/横屏：长边作为高度，短边作为宽度
                    clientWidth = Math.Min(width, height);
                    clientHeight = Math.Max(width, height);
                    hasClientSize = true;
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(ex, "读取窗口客户区尺寸失败，跳过尺寸校验");
        }

        var descriptor = new WindowDescriptor
        {
            ProcessName = processName,
            ProcessPath = processPath,
            ClassName = className.ToString(),
            Title = title,
            ClientWidth = clientWidth,
            ClientHeight = clientHeight,
            HasClientSize = hasClientSize,
            IsVisible = true
        };

        // 找到第一条命中的规则。保留“最后一条未命中原因”用于诊断：
        // 尺寸不匹配是最常见的“明明在通话却不录”，要能在日志里直接看到实际/配置尺寸。
        MonitoredWindow? matched = null;
        string lastReason = "";
        foreach (MonitoredWindow rule in _monitoredWindows)
        {
            if (WindowRuleMatcher.Matches(rule, descriptor, out string reason))
            {
                matched = rule;
                lastReason = reason;
                break;
            }

            lastReason = reason;
        }

        if (matched == null)
        {
            logger.Debug($"窗口未命中任何监控规则: {processName} | {className} | {SafeTitleForLog(title)}；最后原因={lastReason}");
            return false;
        }

        if (requireCalibrated && !(matched.SizeCheckEnabled && matched.Width.HasValue && matched.Height.HasValue))
        {
            // 补扫没有"窗口刚被创建"这个时机信息，宽松规则（例如标题含"微信"）会把聊天主窗口
            // 误判成通话窗口，助手一启动就自己录起来。所以补扫只认校准过具体尺寸的规则。
            logger.Info($"补扫跳过未校准尺寸的规则命中: {matched.DisplayName}");
            return false;
        }

        if (lastReason.StartsWith("客户区尺寸不匹配", StringComparison.Ordinal))
        {
            string msg =
                $"通话窗口尺寸不匹配（{matched.DisplayName}），本次未自动录音。{lastReason}。" +
                "请在通话中点「添加监控窗口」重新校准，或取消该行的「启用大小检测」";
            logger.Info(msg);
            _logms?.LogMessage(msg, "系统");
            return false;
        }

        _logms?.LogMessage($"检测到通话窗口: {title}", "系统");
        // 到这一步才算"我们认了这个通话窗口"。钩子里的粗匹配表不能当这个依据：
        // 微信主窗口的类名同样是 Qt51514QWindowIcon、标题同样含"微信"，只要配置里有这么一条
        // 宽松规则，主窗口就永远在粗匹配表里"活着"，于是停录判断和看门狗都被它压住——
        // 通话早就结束了，录音还在录、麦克风还被本进程占着（"关掉重开也不解决"的一种）。
        _windowMonitor?.TrackAcceptedCallWindow(hwnd, $"{processName} | {title}");
        WindowCreated?.Invoke(this, hwnd);
        return true;
    }

    /// <summary>窗口标题在诊断日志里统一走 WindowMonitor 的脱敏策略</summary>
    private static string SafeTitleForLog(string title) => WindowMonitor.SafeTitle(title);

    /// <summary>
    /// 补扫"程序启动前就已经存在的通话窗口"。WinEvent 钩子只报创建/显示事件，
    /// 所以在通话进行中重启助手时，那个通话窗口永远报不出来 —— 这一通电话就只能手按快捷键。
    /// </summary>
    /// <returns>补扫判定为通话窗口并已上报的数量</returns>
    public int SeedExistingCallWindows()
    {
        int fired = 0;
        int looked = 0;
        var notes = new List<string>();
        var samples = new List<string>();

        _windowMonitor?.ForEachVisibleTopWindow(hwnd =>
        {
            try
            {
                looked++;
                if (samples.Count < 8)
                {
                    samples.Add($"#{hwnd:X} {DescribeWindow(hwnd)}");
                }

                if (TryAcceptWindow(hwnd, requireCalibrated: true))
                {
                    // 必须登记给底层钩子：否则窗口消失时它认不出这个句柄，销毁事件不上报，录音永远停不下来
                    _windowMonitor?.TrackExistingWindow(hwnd, DescribeWindow(hwnd));
                    fired++;
                    return true;
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "补扫单个窗口判定失败");
            }

            return true;
        });

        if (fired == 0 && looked > 0)
        {
            notes.Add("没有一条已校准尺寸的规则命中这些窗口");
        }

        if (looked > 0)
        {
            string summary = $"补扫已存在的通话窗口：看了 {looked} 个可见顶层窗口，认定 {fired} 个";
            logger.Info(summary);
            _logms?.LogDetail(summary + (fired == 0 && notes.Count > 0 ? "；" + string.Join("；", notes) : ""), "系统");

            if (fired == 0 && samples.Count > 0)
            {
                // 现场要回答的就是"为什么没认出来"：把看到的窗口样本留在 Debug 级里
                logger.Debug("补扫样本: " + string.Join(" | ", samples));
            }
        }

        return fired;
    }

    /// <summary>补扫诊断用：把一个窗口的判定输入原样写出来，现场只看这一行就知道为什么不命中</summary>
    private static string DescribeWindow(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(256);
            WindowMonitor.GetClassName(hwnd, sb, sb.Capacity);
            WindowMonitor.GetWindowThreadProcessId(hwnd, out uint pid);
            string processName = " ?";
            try
            {
                processName = Process.GetProcessById((int)pid).ProcessName;
            }
            catch
            {
            }

            string title = WindowInfo.GetWindowTitle(hwnd);
            string size = "?x?";
            if (NativeMethods.GetClientRect(hwnd, out NativeMethods.RECT r))
            {
                int w = Math.Abs(r.Right - r.Left);
                int h = Math.Abs(r.Bottom - r.Top);
                size = $"{Math.Min(w, h)}x{Math.Max(w, h)}";
            }

            return $"proc={processName} class={sb} title=\"{title}\" client={size}";
        }
        catch (Exception ex)
        {
            return "读取失败:" + ex.GetType().Name;
        }
    }

    private void OnWindowDestroyed(object sender, IntPtr hwnd)
    {
        // 窗口没了/藏了，它就不再是"还活着的通话窗口"，必须从认可表里摘掉：
        // 隐藏中的窗口 IsWindow 仍然为真，留着它就把下一次挂断的停录判断一直挡住。
        _windowMonitor?.UntrackAcceptedCallWindow(hwnd);
        WindowDestroyed?.Invoke(this, hwnd);
    }

    /// <summary>
    /// 当前是否还有一个"已认作通话窗口"的窗口活着。给界面层的看门狗用：
    /// 结束事件因为任何原因没送到时，这是唯一能判断"通话真的结束了"的外部依据。
    /// 只认服务层真正认可过的句柄（不是钩子里的粗匹配表）。
    /// </summary>
    public bool AnyTrackedCallWindowAlive()
    {
        return _windowMonitor != null && _windowMonitor.AnyAcceptedCallWindowAlive();
    }

    /// <summary>
    /// 看门狗用的版本：以"当前盯着的那个通话窗口第一次被认可的时刻"为否决基准。
    /// 比它更早被认可的窗口（还是那个全天可见的微信主窗口）不再有能力把看门狗永远压住 ——
    /// 结束事件丢了的时候看门狗是唯一的兜底，压住它就等于录音停不下来、麦克风一直被占。
    /// </summary>
    public bool AnyTrackedCallWindowAlive(IntPtr callHwnd)
    {
        var monitor = _windowMonitor;
        if (monitor == null) return false;
        return monitor.AnyAcceptedCallWindowAliveSince(monitor.AcceptedAt(callHwnd));
    }

    /// <summary>
    /// 某个通话窗口消失后，"这一通电话"到底结束了没有。
    /// 微信系的通话窗口经常成对/接力出现（通话主窗 + 小窗、悬浮窗，或者切窗口时先 HIDE 一个再换一个新句柄），
    /// 而钩子只会在窗口**出现的那一次**报 CREATE。所以只要还有一个已登记的通话窗口活着就绝不能停录：
    /// 一停，那个仍然活着的窗口不会再触发启动事件，这通电话的后半段就永远录不上 ——
    /// 现场表现正是"助手和微信冲突、打完这通再打下一通就不行，重开软件也只是重新等到下一个 CREATE"。
    /// 返回还活着的那个句柄（界面层要把看门狗改挂到它上面），返回 null 才表示真的没有别的通话窗口了。
    /// </summary>
    public IntPtr? SurvivingCallWindowAfter(IntPtr gone)
    {
        var monitor = _windowMonitor;
        if (monitor == null) return null;

        // 只把"还看得见"的窗口当作还在通话：隐藏中的窗口 IsWindow 依然为真，
        // 而 HIDE 本来就是结束信号。以前这里只看存在性，于是只要某个已认可窗口的 HIDE 事件没送到
        // （监控换实例、钩子队列溢出、微信只藏不销毁），它就永远挡住每一次挂断的停录：
        // 录音不结束、临时轨一直涨、麦克风被本进程占死 —— 用户说的"和微信冲突、重开也不解决"里就有这一种。
        int removedBefore = monitor.RemovedInvisibleWindows;
        int skippedBefore = monitor.SkippedPreBaselineVetoes;
        // 否决基准 = 结束的那个窗口自己第一次被认可的时刻。比它更早被认可的窗口没有资格说
        // "这一通电话还没结束"：典型就是微信主窗口（全天可见、从不销毁，靠一条不校验尺寸的宽松规则进的表）。
        // 以前它能把每一次挂断的停录都挡掉，录音不收尾、麦克风一直被本进程占着 ——
        // 用户说的"和微信冲突、关掉重开也不解决"里，窗口侧那半就是这个。
        // 同一通里接力出现的小窗/悬浮窗认可时刻不早于基准，否决权保留；
        // 基准取不到（那个窗口我们根本没认可过）时维持旧行为，宁可不省这一次停录。
        var survivors = monitor.VisibleAcceptedWindowsSince(monitor.AcceptedAt(gone));
        if (monitor.RemovedInvisibleWindows > removedBefore)
        {
            _logms?.LogDetail(
                $"有 {monitor.RemovedInvisibleWindows - removedBefore} 个已认可的通话窗口只是被隐藏" +
                "（没收到它的结束事件），不再当作还在通话，否则录音停不下来、麦克风一直被占", "系统");
        }
        if (monitor.SkippedPreBaselineVetoes > skippedBefore)
        {
            _logms?.LogDetail(
                $"有 {monitor.SkippedPreBaselineVetoes - skippedBefore} 个已认可窗口比这一通的通话窗口更早被认可" +
                "（通常是微信主窗口），不再让它们否决停录；要让它重新有否决权，请给该行勾上「启用大小检测」或重新校准", "系统");
        }

        foreach (var entry in survivors)
        {
            IntPtr hwnd = entry.Key;
            if (hwnd == IntPtr.Zero || hwnd == gone) continue;
            return hwnd;
        }

        // 注意：这里绝不把"消失的那个句柄"本身当成还活着。钩子里 EVENT_OBJECT_HIDE 也算结束信号，
        // 而隐藏中的窗口 IsWindow 依然为真 —— 若把它当作"通话还在"，某些只隐藏不销毁的通话窗口
        // 会让录音永远停不下来（麦克风一直被占，比少录一段伤害大得多）。
        return null;
    }

    public void Reinitialize()
    {
        var old = _windowMonitor;

        // Dispose 内部会等事件工作线程把在途事件处理完（最多 1 秒），所以快照放在 Dispose 之后：
        // 这一秒里被正常销毁并登记清除的窗口不会再被交接过来。
        old?.Dispose();
        var carried = old?.SnapshotTrackedWindows();
        var carriedAccepted = old?.SnapshotAcceptedCallWindows();
        _windowMonitor = null;

        InitializeWindowMonitor();

        // 两张表都要交接：粗匹配表决定"新钩子认不认这个句柄的销毁"，
        // 认可表决定"停录判断和看门狗认不认这通电话还在"。只交接前者会让后者清零，
        // 于是正在录的那一通被判定成"没有已认可的通话窗口"，看门狗可以随便停。
        var carriedMap = new Dictionary<IntPtr, string>();
        if (carried != null)
            foreach (var e in carried) carriedMap[e.Key] = e.Value;
        var acceptedSet = new HashSet<IntPtr>();
        if (carriedAccepted != null)
        {
            foreach (var e in carriedAccepted)
            {
                acceptedSet.Add(e.Key);
                if (!carriedMap.ContainsKey(e.Key)) carriedMap[e.Key] = e.Value;
            }
        }

        if (carriedMap.Count == 0) return;

        // 关键交接：那张"已认作通话窗口"的表是实例级的，换实例就等于清零。
        // 而监控配置在通话进行中改是会换实例的（助手自己就提示"请在通话中点「添加监控窗口」重新校准"，
        // 勾选/取消「启用大小检测」、删除某一行也一样）。不交接的话，正在录的那个窗口消失时
        // 新 monitor 只看到一个"从没认识过的句柄"，销毁事件不上报 —— 录音永远停不下来，
        // 麦克风一直被占着：下一通电话就和微信抢同一个蓝牙免提端点（用户说的"关掉软件重开也不解决"
        // 里有一部分就是这个，因为 ✕ 只是隐藏到托盘，那个卡住的录音还在原进程里跑）。
        int kept = 0;
        int reposted = 0;
        foreach (var entry in carriedMap)
        {
            IntPtr hwnd = entry.Key;

            // 先登记再验活：登记之后才发生的销毁一定能被新钩子认出来；
            // 反过来（先验活再登记）就会漏掉"验活和登记之间窗口消失"这一小段时间。
            _windowMonitor?.TrackExistingWindow(hwnd, entry.Value);
            if (acceptedSet.Contains(hwnd)) _windowMonitor?.TrackAcceptedCallWindow(hwnd, entry.Value);

            if (WindowMonitor.WindowStillExists(hwnd))
            {
                kept++;
                continue;
            }

            // 窗口其实已经没了：它的销毁事件多半正好落在"旧钩子已卸载、新钩子还没装上"的空档里。
            // 补发一次结束，否则这一通电话的录音就卡在停不下来的状态。
            _windowMonitor?.UntrackWindow(hwnd);
            _windowMonitor?.UntrackAcceptedCallWindow(hwnd);
            RaiseWindowDestroyed(hwnd);
            reposted++;
        }

        string msg = $"监控配置重建：交接在途通话窗口 {kept} 个" + (reposted > 0 ? $"，补发已消失窗口 {reposted} 个" : "");
        logger.Info(msg);
        _logms?.LogDetail(msg, "系统");
    }

    /// <summary>把一个已经确认消失的通话窗口的结束事件送回 UI 线程</summary>
    private void RaiseWindowDestroyed(IntPtr hwnd)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            // 没有界面线程可投递（例如尚未创建窗口），直接同步上报，保证停止信号不丢
            WindowDestroyed?.Invoke(this, hwnd);
            return;
        }

        dispatcher.BeginInvoke(() => WindowDestroyed?.Invoke(this, hwnd));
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
            _windowMonitor?.Dispose();
            _windowMonitor = null;
        }

        _disposed = true;
    }

    ~WindowMonitorService()
    {
        Dispose(false);
    }

}