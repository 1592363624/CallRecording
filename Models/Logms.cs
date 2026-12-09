using System.Collections.ObjectModel;
using System.Windows;
using NLog;

namespace CallRecording.Models
{
    public class Logms
    {
        private readonly ObservableCollection<string> _logs;
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// 界面日志最多保留多少条。默认 2000 条，可由配置「界面日志最大条数」覆盖。
        /// 界面集合无上限时，长时间运行会一直涨，ListBox 的滚动和内存都会越来越差。
        /// </summary>
        private readonly int _maxUiLines;

        public Logms()
        {
            _logs = new ObservableCollection<string>();
            _maxUiLines = 2000;
        }

        public Logms(ObservableCollection<string> logs, int maxUiLines = 2000)
        {
            _logs = logs;
            _maxUiLines = Math.Max(100, maxUiLines);
        }

        /// <summary>用户需要看到的事件：界面 + 文件</summary>
        public void LogMessage(string message, string softwareName)
        {
            Write(true, LogLevel.Info, message, softwareName, null);
        }

        /// <summary>警告级：不影响本次录音继续，但用户需要知道（例如已降级为仅麦克风）</summary>
        public void LogWarning(string message, string softwareName)
        {
            Write(true, LogLevel.Warn, message, softwareName, null);
        }

        /// <summary>错误级：带完整堆栈写入文件日志，便于定位端点失效/设备被占用类问题</summary>
        public void LogError(string message, string softwareName, Exception? exception = null)
        {
            Write(true, LogLevel.Error, message, softwareName, exception);
        }

        /// <summary>
        /// 诊断细节：只写文件，不进界面。
        /// 端点混音格式、实例路径、采集参数这类行每次录音都有十几条，全塞进界面就没法看了；
        /// 但它们又是排查"录出来无声/变速"时唯一能定位问题的证据，必须留在日志文件里。
        /// 按 Info 落盘，保证默认日志等级下文件里一定有。
        /// </summary>
        public void LogDetail(string message, string softwareName)
        {
            Write(false, LogLevel.Info, message, softwareName, null);
        }

        /// <summary>
        /// 调试级：只写文件，且只在日志等级为 Debug 时产生输出。
        /// 全量音频设备表在端点多的机器上要几秒，不能按 Info 每次录音都打印。
        /// </summary>
        public void LogDebug(string message, string softwareName)
        {
            if (!Logger.IsDebugEnabled) return;
            Write(false, LogLevel.Debug, message, softwareName, null);
        }

        /// <summary>
        /// 当前是否会输出 Debug 日志。
        /// 用于让"只为诊断存在"的昂贵采集（例如枚举全部音频端点，实测要 3 秒）真正跳过，
        /// 而不是枚举完再丢弃。
        /// </summary>
        public bool IsDebugEnabled => Logger.IsDebugEnabled;

        private void Write(bool toUi, LogLevel level, string message, string softwareName, Exception? exception)
        {
            // 文件日志里保留 [会话标识]，与界面显示一致：用户贴日志排查时需要知道是哪一次录音
            var eventInfo = new LogEventInfo(level, Logger.Name, $"[{softwareName}] {message}") { Exception = exception };
            Logger.Log(eventInfo);

            if (!toUi) return;

            string timestampedMessage = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} - [{softwareName}] {message}";

            // ObservableCollection 不是线程安全的：录音收尾会在工作线程上写日志，
            // 因此统一通过 Dispatcher 投递到 UI 线程更新。
            try
            {
                Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    _logs.Add(timestampedMessage);
                    // 环形缓冲：只裁掉最旧的记录，避免界面集合无限增长
                    while (_logs.Count > _maxUiLines)
                    {
                        _logs.RemoveAt(0);
                    }
                });
            }
            catch
            {
                // 忽略 UI 更新错误，确保日志被记录
            }
        }
    }
}