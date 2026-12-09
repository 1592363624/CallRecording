using System.IO;
using System.IO.Compression;
using System.Reflection;
using CallRecording.Models;
using MySharedProject.Model;
using Newtonsoft.Json.Linq;

namespace CallRecording.Services;

/// <summary>
/// 诊断包导出：把日志、脱敏后的配置和环境摘要打成一个 zip，方便用户反馈问题时一次性提供现场。
/// 默认不包含窗口标题、设备码、用户名等敏感信息。
/// </summary>
public sealed class DiagnosticBundleService
{
    private readonly Logms _logms;

    public DiagnosticBundleService(Logms logms)
    {
        _logms = logms;
    }

    /// <summary>生成诊断包并返回 zip 路径</summary>
    public string CreateBundle()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CallRecording",
            "diagnostics");
        Directory.CreateDirectory(root);

        string zipPath = Path.Combine(root, $"CallRecording-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddLogs(archive);
            AddSanitizedConfig(archive);
            AddSystemSummary(archive);
        }

        CleanupOldBundles(root);
        _logms.LogMessage($"诊断包已导出: {zipPath}", "诊断");
        return zipPath;
    }

    private static void AddLogs(ZipArchive archive)
    {
        string logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        if (!Directory.Exists(logDirectory)) return;

        foreach (string file in Directory.EnumerateFiles(logDirectory, "*.log"))
        {
            try
            {
                ZipArchiveEntry entry = archive.CreateEntry("logs/" + Path.GetFileName(file));
                using Stream entryStream = entry.Open();
                // NLog 可能仍持有写入句柄：共享读打开，拿不到就跳过这一份，不能因此让整个导出失败
                using FileStream source = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                source.CopyTo(entryStream);
            }
            catch
            {
                // 单个日志文件失败不影响其它文件
            }
        }
    }

    private static void AddSanitizedConfig(ZipArchive archive)
    {
        try
        {
            string configPath = ConfigurationHelper.ConfigFilePath;
            if (!File.Exists(configPath)) return;

            string sanitized = SanitizeConfig(File.ReadAllText(configPath));
            ZipArchiveEntry entry = archive.CreateEntry("appsettings.sanitized.json");
            using StreamWriter writer = new(entry.Open());
            writer.Write(sanitized);
        }
        catch
        {
            // 配置不可读时只导出日志
        }
    }

    /// <summary>
    /// 脱敏配置文本：删除设备码、用户名、授权相关键，保留录音/窗口/超时等排查需要的参数。
    /// 独立成静态方法便于单元测试。
    /// </summary>
    public static string SanitizeConfig(string json)
    {
        try
        {
            JObject config = JObject.Parse(json);
            string[] sensitiveKeys =
            {
                "User", "Device_code", "Device_info", "ComputerUserName",
                "Skey", "Vkey", "gen_key"
            };

            foreach (string key in sensitiveKeys)
            {
                config.Property(key, StringComparison.OrdinalIgnoreCase)?.Remove();
            }

            return config.ToString(Newtonsoft.Json.Formatting.Indented);
        }
        catch
        {
            return "{}";
        }
    }

    private static void AddSystemSummary(ZipArchive archive)
    {
        ZipArchiveEntry entry = archive.CreateEntry("system-info.txt");
        using StreamWriter writer = new(entry.Open());

        Version? version = Assembly.GetExecutingAssembly().GetName().Version;
        writer.WriteLine("通话录音助手 诊断摘要");
        writer.WriteLine("导出时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        writer.WriteLine("程序版本: " + (version?.ToString() ?? "unknown"));
        writer.WriteLine("操作系统: " + Environment.OSVersion);
        writer.WriteLine("64位进程: " + Environment.Is64BitProcess);
        writer.WriteLine("程序目录: " + AppContext.BaseDirectory);
        writer.WriteLine("配置路径: " + ConfigurationHelper.ConfigFilePath);
        writer.WriteLine("录音目录: " + ConfigurationHelper.GetSetting("OutputDirectory"));
        writer.WriteLine("音频格式: " + ConfigurationHelper.GetSetting("音频格式"));
        writer.WriteLine("日志目录: " + Path.Combine(AppContext.BaseDirectory, "logs"));
    }

    private static void CleanupOldBundles(string root)
    {
        try
        {
            int keep = SettingsReader.GetInt("诊断包保留数量", 10);
            if (keep <= 0) return;

            FileInfo[] files = new DirectoryInfo(root)
                .GetFiles("CallRecording-diag-*.zip")
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToArray();

            foreach (FileInfo file in files.Skip(keep))
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}
