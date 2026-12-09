using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Microsoft.Toolkit.Uwp.Notifications;
using MySharedProject;
using MySharedProject.Model;
using NLog;

namespace CallRecording.Models
{
    public static class Utils
    {
        private const string AppSettingsFileName = "appsettings.json";

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public static string GetFormattedTime()
        {
            return DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        }

        /// <summary>
        /// 获取窗口逻辑像素宽高（已考虑 DPI 缩放）
        /// </summary>
        /// <param name="hWnd">窗口句柄</param>
        /// <returns>Size 宽高（逻辑像素）</returns>
        public static Size GetWindowSize(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
                return new Size(0, 0);

            if (!GetWindowRect(hWnd, out RECT rect))
                return new Size(0, 0);

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;

            // 获取 DPI 缩放因子
            double dpi = GetDpiForWindow(hWnd);
            double scale = dpi / 96.0;

            return new Size(width / scale, height / scale);
        }

        /// <summary>
        /// Win11系统通知
        /// </summary>
        /// <param name="AddText">通知内容</param>
        public static void msg(string AddText)
        {
            new ToastContentBuilder()
                .AddText(AddText)
                .Show();
        }


        /// <summary>
        /// 运行时修改全局 NLog 等级
        /// </summary>
        public static void SetGlobalLogLevel(LogLevel nlogLevel)
        {
            foreach (var rule in LogManager.Configuration.LoggingRules)
            {
                // 先全部禁用
                rule.DisableLoggingForLevels(LogLevel.Trace, LogLevel.Fatal);

                if (nlogLevel != LogLevel.Off)
                {
                    // 允许 >= nlogLevel 的日志等级
                    foreach (var lvl in new[]
                             {
                                 LogLevel.Trace, LogLevel.Debug, LogLevel.Info,
                                 LogLevel.Warn, LogLevel.Error, LogLevel.Fatal
                             })
                    {
                        if (lvl.Ordinal >= nlogLevel.Ordinal)
                            rule.EnableLoggingForLevel(lvl);
                    }
                }
            }

            LogManager.ReconfigExistingLoggers();
        }


        public static string DecodeBase64String(string base64EncodedData)
        {
            // 将Base64编码的字符串转换为字节流
            byte[] base64EncodedBytes = Convert.FromBase64String(base64EncodedData);

            // 将字节流解码为字符串
            string decodedString = Encoding.UTF8.GetString(base64EncodedBytes);

            return decodedString;
        }

        public static string GenerateFilename(string savePath, string softwareName, string extension)
        {
            return Path.Combine(savePath, $"{GetFormattedTime()}_{softwareName}_通话录音.{extension}");
        }

        /// <summary>
        /// 返回软件启动次数
        /// </summary>
        /// <returns></returns>
        public static int 软件启动次数add()
        {
            int.TryParse(ConfigurationHelper.GetSetting("启动软件次数"), out int startupCount);
            startupCount++;
            ConfigurationHelper.SetSetting("启动软件次数", startupCount.ToString());
            return startupCount;
        }

        /// <summary>
        /// 返回监控通话次数
        /// </summary>
        /// <returns></returns>
        public static int 通话监控次数add()
        {
            int.TryParse(ConfigurationHelper.GetSetting("监控通话次数"), out int recCount);
            recCount++;
            ConfigurationHelper.SetSetting("监控通话次数", recCount.ToString());
            return recCount;
        }

        public static (long 总大小, long 已用空间, long 可用空间) GetDiskInfoInMB(string path)
        {
            DriveInfo driveInfo = new DriveInfo(Path.GetPathRoot(path));

            if (driveInfo.IsReady)
            {
                long totalSizeMB = driveInfo.TotalSize;
                long availableFreeSpaceMB = driveInfo.AvailableFreeSpace;
                long usedSpaceMB = totalSizeMB - availableFreeSpaceMB;


                return (totalSizeMB, usedSpaceMB, availableFreeSpaceMB);
            }
            else
            {
                return (0, 0, 0); // 返回默认值
            }
        }

        public static long GetFolderSize(string folderPath)
        {
            long folderSize = 0;

            // 获取文件夹中的所有文件
            try
            {
                DirectoryInfo dirInfo = new DirectoryInfo(folderPath);

                // 累计当前文件夹的文件大小
                foreach (FileInfo file in dirInfo.GetFiles())
                {
                    folderSize += file.Length;
                }

                // 递归获取子文件夹中的文件大小
                foreach (DirectoryInfo subDir in dirInfo.GetDirectories())
                {
                    folderSize += GetFolderSize(subDir.FullName); // 递归调用
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"获取文件夹大小时出错: {ex.Message}");
            }

            return folderSize;
        }

        public static long GetRecSize(string folderPath)
        {
            long totalFileSize = 0;

            // 获取指定目录下的所有文件，并过滤文件名包含“通话录音”的文件
            try
            {
                DirectoryInfo dirInfo = new DirectoryInfo(folderPath);

                // 遍历当前目录中符合条件的文件
                foreach (FileInfo file in dirInfo.GetFiles("*通话录音*"))
                {
                    totalFileSize += file.Length; // 累加符合条件文件的大小
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"获取文件大小时出错: {ex.Message}");
            }

            return totalFileSize;
        }

        public static string FormatSize(long sizeInBytes)
        {
            // 将字节大小转换为合适的单位（KB, MB, GB等）
            double size = sizeInBytes;
            string[] sizeUnits = { "Bytes", "KB", "MB", "GB", "TB" };
            int unitIndex = 0;

            while (size >= 1024 && unitIndex < sizeUnits.Length - 1)
            {
                size /= 1024;
                unitIndex++;
            }

            return $"{size:F2} {sizeUnits[unitIndex]}";
        }


        /// <summary>
        /// 检查并确保 appsettings.json 存在
        /// </summary>
        public static void EnsureAppSettingsFile()
        {
            // 获取当前应用程序执行目录
            // string appDirectory = AppDomain.CurrentDomain.BaseDirectory;
            // 确定 appsettings.json 路径
            // string RootPath = Path.Combine(appDirectory, AppSettingsFileName);   //软件根目录(单文件的时候是在临时目录C:\Users\<你用户名>\AppData\Local\Temp\.net\<程序名>\<随机hash>\)
            string appSettingsPath = DataSource.Configurationfilepath; //"C:\\Shell\\CallRecording\\appsettings.json"
            string exePath = Path.GetDirectoryName(Environment.ProcessPath);
            string NLogPath = Path.Combine(exePath, "NLog.config");
            // 文件字典：嵌入资源名 -> 输出路径
            var resourceToPathMap = new Dictionary<string, string>
            {
                { "CallRecording.appsettings.json", appSettingsPath },
                { "CallRecording.NLog.config", NLogPath }
            };

            foreach (var kvp in resourceToPathMap)
            {
                string resourceName = kvp.Key;
                string outputPath = kvp.Value;

                if (File.Exists(outputPath))
                {
                    Debug.WriteLine($"{Path.GetFileName(outputPath)} 已存在，跳过释放");
                }
                else
                {
                    Debug.WriteLine($"{Path.GetFileName(outputPath)} 不存在，开始释放");
                    ReleaseEmbeddedResources(new Dictionary<string, string>
                    {
                        { resourceName, outputPath }
                    });
                }
            }


            // 确保下载缓存目录存在
            string directoryPath = Path.GetDirectoryName("C:\\Shell\\Download");
            if (!Directory.Exists(directoryPath))
            {
                Directory.CreateDirectory(directoryPath);
            }
        }

        /// <summary>
        /// 从嵌入式资源释放 appsettings.json 到指定路径
        /// </summary>
        /// <param name="outputPath">输出的路径</param>
        private static void ReleaseEmbeddedResources(Dictionary<string, string> resourceToPathMap)
        {
            var assembly = Assembly.GetExecutingAssembly();

            foreach (var kvp in resourceToPathMap)
            {
                string resourceName = kvp.Key; // 比如 "CallRecording.appsettings.json"
                string outputPath = kvp.Value; // 比如 @"C:\MyApp\appsettings.json"

                using (Stream resourceStream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (resourceStream == null)
                    {
                        throw new FileNotFoundException($"嵌入式资源 {resourceName} 未找到");
                    }

                    string directoryPath = Path.GetDirectoryName(outputPath);
                    if (!Directory.Exists(directoryPath))
                    {
                        Directory.CreateDirectory(directoryPath);
                    }

                    using (FileStream fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
                    {
                        resourceStream.CopyTo(fileStream);
                    }
                }

                Debug.WriteLine($"{resourceName} 已释放到 {outputPath}");
            }
        }


        /// <summary>
        /// 解压缩zip文件
        /// </summary>
        /// <param name="zipFilePath"></param>
        /// <param name="destinationFolder"></param>
        public static void UnzipFile(string zipFilePath, string destinationFolder)
        {
            try
            {
                // 确保目标目录存在，如果不存在则创建
                if (!Directory.Exists(destinationFolder))
                {
                    Directory.CreateDirectory(destinationFolder);
                }

                // 使用 ZipFile 解压文件
                ZipFile.ExtractToDirectory(zipFilePath, destinationFolder);
                Console.WriteLine($"文件解压缩成功，解压至 {destinationFolder}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"解压缩过程中发生错误: {ex.Message}");
            }
        }

        /// <summary>
        /// 用于释放更新文件的脚本
        /// </summary>
        public static void UnzipBat()
        {
            // 获取当前应用程序路径（自动处理路径格式）
            // string appPath = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');    //Shadow Copy 或 Single-File Publish 机制可能会导致路径错误
            string appPath = Environment.CurrentDirectory;

            // 定义.bat文件路径
            string batFilePath = Path.Combine(appPath, "temp_script.bat");

            try
            {
                // string batContent = GlobalsVariables.gv.script;
                // 原始批处理模板
                string batContent = @"@echo off
setlocal enabledelayedexpansion

REM ################ 核心逻辑 ################
REM 强制设置目标路径为当前脚本所在目录
set ""TargetDir=%~dp0""
set ""TargetDir=%TargetDir:\=/%""
set ""TargetDir=%TargetDir:/=\%""
if ""%TargetDir:~-1%""=="""" set ""TargetDir=%TargetDir:~0,-1%""
REM ##########################################


REM 结束进程
tasklist /FI ""IMAGENAME eq CallRecording.exe"" 2>NUL | find /I ""CallRecording.exe"" >NUL && taskkill /F /IM ""CallRecording.exe""

REM 解压固定路径的ZIP
powershell -Command ""Expand-Archive -Path '%TargetDir%\CallRecording.zip' -DestinationPath '%TargetDir%' -Force""

REM 清理固定路径的ZIP
del /F /Q ""%TargetDir%\CallRecording.zip"" >nul 2>&1

REM 启动程序
start """" /D ""%TargetDir%"" CallRecording.exe

REM 自删除
start """" /B cmd /c ""timeout /t 1 /nobreak >nul & del /F /Q ""%~f0""""
exit
";

                // 仅替换目标路径为当前程序目录
                batContent = batContent.Replace("set \"TargetDir=%~dp0\"", $"set \"TargetDir={appPath}\"");

                File.WriteAllText(batFilePath, batContent);
                // 静默运行批处理
                using (Process process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = batFilePath,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    process.Start();
                    process.WaitForExit();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"操作失败: {ex}");
            }
            finally
            {
                if (File.Exists(batFilePath))
                {
                    try
                    {
                        File.Delete(batFilePath);
                    }
                    catch
                    {
                        /* 忽略清理失败 */
                    }
                }
            }
        }

        /// <summary>
        /// 初始化appsettings.json设置官方认定的默认值
        /// </summary>
        public static void InitAppsettings()
        {
            // 新增键统一用这个幂等助手补齐：老用户的 appsettings.json 里没有这些键，
            // 不补的话它们只会在第一次读取时被写成 "NULL"，用户按日志提示去调参时找不到键名。
            void EnsureDefault(string key, string defaultValue)
            {
                try
                {
                    if (ConfigurationHelper.GetSetting(key) == "NULL")
                        ConfigurationHelper.SetSetting(key, defaultValue);
                }
                catch
                {
                    // 配置只读/被占用时不能让"补默认值"把启动流程带崩：
                    // 各读取方都有代码内默认值，缺键不影响录音。
                }
            }

            if (ConfigurationHelper.GetSetting("OutputDirectory") == "NULL")
            {
                ConfigurationHelper.SetSetting("OutputDirectory", "Recordings/");
            }

            if (ConfigurationHelper.GetSetting("Device_info") == "NULL")
            {
                ConfigurationHelper.SetSetting("Device_info", "NULL");
            }

            if (ConfigurationHelper.GetSetting("Device_code") == "NULL")
            {
                ConfigurationHelper.SetSetting("Device_code", "NULL");
            }

            if (ConfigurationHelper.GetSetting("ComputerUserName") == "NULL")
            {
                ConfigurationHelper.SetSetting("ComputerUserName", "NULL");
            }

            if (ConfigurationHelper.GetSetting("User") == "NULL")
            {
                ConfigurationHelper.SetSetting("User", "NULL");
            }

            if (ConfigurationHelper.GetSetting("Is_Rge") == "NULL")
            {
                ConfigurationHelper.SetSetting("Is_Rge", "N");
            }

            if (ConfigurationHelper.GetSetting("是否开机自启") == "NULL")
            {
                ConfigurationHelper.SetSetting("是否开机自启", "False");
            }

            if (ConfigurationHelper.GetSetting("是否隐身模式启动") == "NULL")
            {
                ConfigurationHelper.SetSetting("是否隐身模式启动", "False");
            }

            if (ConfigurationHelper.GetSetting("音频采样率") == "NULL")
            {
                ConfigurationHelper.SetSetting("音频采样率", "48000");
            }

            if (ConfigurationHelper.GetSetting("声道数") == "NULL")
            {
                ConfigurationHelper.SetSetting("声道数", "2");
            }

            // 强制使用固定录音格式：
            // False(默认) = 采集格式跟随每个端点自己的混音格式。蓝牙耳机免提麦克风通常是 16000Hz/单声道，
            //                       固定成 48000Hz/2声道 会被系统判为不支持的格式，可能引起端点重建、通话双端无声。
            // True  = 强制使用下面的 音频采样率/声道数（仅在个别声卡需要时才建议打开）。
            if (ConfigurationHelper.GetSetting("强制使用固定录音格式") == "NULL")
            {
                ConfigurationHelper.SetSetting("强制使用固定录音格式", "False");
            }

            // 蓝牙录音策略：自动 = 先开麦克风，等免提协议切换完成后再重新解析默认播放设备并挂载系统声音采集；
            // 仅麦克风 = 完全不采集系统声音（老-real 兼容档，遇到仍然无声的用户可用）；双路同时 = 旧版同时启动两路。
            if (ConfigurationHelper.GetSetting("蓝牙录音策略") == "NULL")
            {
                ConfigurationHelper.SetSetting("蓝牙录音策略", "自动");
            }

            // 蓝牙免提切换等待毫秒：策略=自动 且识别到蓝牙免提场景时，挂载系统声音采集前的等待时间
            if (ConfigurationHelper.GetSetting("蓝牙端点切换等待毫秒") == "NULL")
            {
                ConfigurationHelper.SetSetting("蓝牙端点切换等待毫秒", "1200");
            }

            // 录音启动/端点重建/收尾策略（3.9.40 新增）
            EnsureDefault("通话窗口出现后延迟毫秒", "1200");
            EnsureDefault("录音设备等待毫秒", "2500");
            EnsureDefault("录音设备轮询毫秒", "300");
            EnsureDefault("端点重建后自动重连", "True");
            EnsureDefault("端点重建重连延迟毫秒", "900");
            EnsureDefault("端点重建重连次数上限", "5");
            EnsureDefault("端点缺失重连间隔毫秒", "8000");
            EnsureDefault("端点丢失时改用其他录音设备", "False");
            EnsureDefault("记录音频设备变化日志", "True");
            EnsureDefault("LogLevel", "Info");
            EnsureDefault("单路释放超时毫秒", "3000");
            EnsureDefault("收尾释放总预算毫秒", "8000");
            EnsureDefault("上一通收尾等待毫秒", "2500");
            EnsureDefault("无数据检查延迟毫秒", "5000");

            // 看门狗/诊断节流等行为参数（3.9.40 新增，全部可在配置里调整）
            EnsureDefault("通话看门狗间隔毫秒", "2000");
            EnsureDefault("通话看门狗判定次数", "2");
            EnsureDefault("停止看门狗超时毫秒", "5000");
            EnsureDefault("端点占用提示冷却毫秒", "30000");
            EnsureDefault("混音失败重试延迟毫秒", "600");
            EnsureDefault("麦克风开录尝试次数", "4");
            EnsureDefault("设备取证最小间隔毫秒", "30000");
            EnsureDefault("启动宽限最小毫秒", "3000");
            EnsureDefault("窗口事件防抖毫秒", "2000");
            EnsureDefault("写入线程退场等待毫秒", "5000");
            EnsureDefault("残留写入线程等待毫秒", "2000");

            if (ConfigurationHelper.GetSetting("音频格式") == "NULL")
            {
                ConfigurationHelper.SetSetting("音频格式", "MP3");
            }

            // 优先录音设备：空 = 自动跟随系统默认。保存物理设备名而不是端点 ID，
            // 因为蓝牙耳机回切后端点 ID 每次都会变。
            if (ConfigurationHelper.GetSetting("优先录音设备") == "NULL")
            {
                ConfigurationHelper.SetSetting("优先录音设备", "");
            }

            if (ConfigurationHelper.GetSetting("启动软件次数") == "NULL")
            {
                ConfigurationHelper.SetSetting("启动软件次数", "0");
            }

            if (ConfigurationHelper.GetSetting("监控通话次数") == "NULL")
            {
                ConfigurationHelper.SetSetting("监控通话次数", "0");
            }

            if (ConfigurationHelper.GetSetting("微信通话窗口宽度") == "NULL")
            {
                ConfigurationHelper.SetSetting("微信通话窗口宽度", "360");
            }

            if (ConfigurationHelper.GetSetting("微信通话窗口高度") == "NULL")
            {
                ConfigurationHelper.SetSetting("微信通话窗口高度", "640");
            }

            if (ConfigurationHelper.GetSetting("是否启用微信窗口大小检测") == "NULL")
            {
                ConfigurationHelper.SetSetting("是否启用微信窗口大小检测", "True");
            }

            if (ConfigurationHelper.GetSetting("监控窗口类名") == "NULL")
            {
                ConfigurationHelper.SetSetting("监控窗口类名", "AudioWnd|ILinkAudioWnd|Qt51514QWindowIcon|要监控的窗口类名");
            }

            if (ConfigurationHelper.GetSetting("监控窗口进程名") == "NULL")
            {
                ConfigurationHelper.SetSetting("监控窗口进程名", "WeChat|Weixin|要监控的窗口进程名");
            }

            if (ConfigurationHelper.GetSetting("监控窗口标题") == "NULL")
            {
                ConfigurationHelper.SetSetting("监控窗口标题", "语音|微信音视频通话|微信");
            }

            // 新版监控窗口列表（JSON 数组），首次启动时写入默认值，由 GlobalMVVM 决定是否替换为迁移自旧 key 的内容
            if (ConfigurationHelper.GetSetting("监控窗口列表") == "NULL")
            {
                ConfigurationHelper.SetSetting("监控窗口列表", string.Empty);
            }

            if (ConfigurationHelper.GetSetting("上次执行检测更新时间") == "NULL")
            {
                ConfigurationHelper.SetSetting("上次执行检测更新时间", "2025-3-5 15:38:14");
            }

            if (ConfigurationHelper.GetSetting("录音快捷键") == "NULL")
            {
                ConfigurationHelper.SetSetting("录音快捷键", "F9");
            }

            if (ConfigurationHelper.GetSetting("结束录音快捷键") == "NULL")
            {
                ConfigurationHelper.SetSetting("结束录音快捷键", "Ctrl+End");
            }

            // 更新模块：可选值 "GitHub"（新模块，比对 GitHub Releases）或 "Legacy"（旧模块，使用 52shell 后端）。
            // 默认使用新模块；如需回滚到老模块，可在此改为 "Legacy"。
            if (ConfigurationHelper.GetSetting("更新模块") == "NULL")
            {
                ConfigurationHelper.SetSetting("更新模块", "GitHub");
            }

            // GitHub镜像：给 GitHub 更新模块用的备用 URL 列表（按顺序尝试）。
            // 多个 URL 用 "|" 分隔，例如：
            //   "https://kkgithub.com/1592363624/CallRecording/releases.atom|https://gh-proxy.com/https://github.com/1592363624/CallRecording/releases.atom"
            // 留空则使用内置默认源（GitHub 直连 + 几个常见国内镜像 + REST API 兜底）。
            if (ConfigurationHelper.GetSetting("GitHub镜像") == "NULL")
            {
                ConfigurationHelper.SetSetting("GitHub镜像", "");
            }
        }
    }
}