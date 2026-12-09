using System.IO;
using CallRecording.Models;

namespace CallRecording.Services;

/// <summary>一次保留策略执行结果（供日志与测试断言）</summary>
public sealed record RetentionResult(int Scanned, int DeletedByAge, int DeletedBySize, long RemainingBytes);

/// <summary>
/// 录音文件保留策略。
/// 默认完全关闭（天数=0 且最大占用=0），只有用户显式配置后才会删除文件；
/// 即使开启，也始终保留最近「录音保留最少文件数」个文件，避免把正在用的录音删掉。
/// </summary>
public sealed class RecordingRetentionService
{
    private readonly Logms _logms;

    public RecordingRetentionService(Logms logms)
    {
        _logms = logms;
    }

    /// <summary>按当前配置在后台执行一次清理；失败只记日志，不影响录音</summary>
    public void ApplyFromSettings(string directory)
    {
        int days = SettingsReader.GetInt("录音保留天数", 0);
        int maxMb = SettingsReader.GetInt("录音最大占用兆字节", 0);
        int minKeep = SettingsReader.GetInt("录音保留最少文件数", 10);
        if (days <= 0 && maxMb <= 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                RetentionResult result = Apply(directory, days, maxMb * 1024L * 1024L, minKeep);
                if (result.DeletedByAge > 0 || result.DeletedBySize > 0)
                {
                    _logms.LogMessage(
                        $"录音保留策略已执行: 扫描 {result.Scanned} 个，按天数删除 {result.DeletedByAge} 个，" +
                        $"按容量删除 {result.DeletedBySize} 个，剩余 {result.RemainingBytes / 1024 / 1024}MB",
                        "存储");
                }
            }
            catch (Exception ex)
            {
                _logms.LogWarning($"录音保留策略执行失败(不影响录音): {ex.Message}", "存储");
            }
        });
    }

    /// <summary>
    /// 纯文件清理逻辑，便于单元测试。
    /// 只处理输出根目录下文件名包含“通话录音”的 mp3/wav，不碰 .tmp、Recovered 或用户其它文件。
    /// </summary>
    public static RetentionResult Apply(
        string directory,
        int retentionDays,
        long maxBytes,
        int minKeepFiles,
        DateTime? nowUtc = null)
    {
        if (!Directory.Exists(directory))
            return new RetentionResult(0, 0, 0, 0);

        DateTime now = nowUtc ?? DateTime.UtcNow;
        int minKeep = Math.Max(0, minKeepFiles);

        List<FileInfo> files = Directory
            .EnumerateFiles(directory, "*通话录音*", SearchOption.TopDirectoryOnly)
            .Where(path =>
            {
                string ext = Path.GetExtension(path);
                return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase);
            })
            .Select(path => new FileInfo(path))
            .Where(file => file.Exists)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();

        int scanned = files.Count;
        int deletedByAge = 0;
        int deletedBySize = 0;

        // 先按天数：始终保留最新的 minKeep 个
        if (retentionDays > 0)
        {
            DateTime cutoff = now.AddDays(-retentionDays);
            foreach (FileInfo file in files.Skip(minKeep))
            {
                if (file.LastWriteTimeUtc >= cutoff) continue;
                if (TryDelete(file)) deletedByAge++;
            }
        }

        // 重新读取剩余文件，再按总容量从旧到新删
        files = Directory
            .EnumerateFiles(directory, "*通话录音*", SearchOption.TopDirectoryOnly)
            .Where(path =>
            {
                string ext = Path.GetExtension(path);
                return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase);
            })
            .Select(path => new FileInfo(path))
            .Where(file => file.Exists)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();

        long totalBytes = files.Sum(file => file.Length);
        if (maxBytes > 0)
        {
            for (int i = files.Count - 1; i >= minKeep && totalBytes > maxBytes; i--)
            {
                FileInfo file = files[i];
                long length = file.Length;
                if (!TryDelete(file)) continue;
                totalBytes -= length;
                deletedBySize++;
            }
        }

        return new RetentionResult(scanned, deletedByAge, deletedBySize, Math.Max(0, totalBytes));
    }

    private static bool TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
