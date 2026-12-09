using System.IO;

namespace CallRecording.Services;

/// <summary>
/// 配置路径决策与旧路径迁移。抽成纯函数后可以单测：
/// 环境变量 > 便携模式 > 当前用户目录；旧 C:\Shell 配置只在首次启动复制一次。
/// </summary>
public static class ConfigPathResolver
{
    public const string LegacyConfigPath = @"C:\Shell\CallRecording\appsettings.json";

    public sealed record Resolution(string ConfigPath, bool Migrated, string? MigrationError);

    public static Resolution Resolve(
        string? environmentOverride,
        string exeDirectory,
        string localAppData,
        string legacyPath = LegacyConfigPath)
    {
        if (!string.IsNullOrWhiteSpace(environmentOverride))
        {
            return new Resolution(Path.GetFullPath(environmentOverride), false, null);
        }

        if (File.Exists(Path.Combine(exeDirectory, "portable.flag")))
        {
            return new Resolution(Path.Combine(exeDirectory, "appsettings.json"), false, null);
        }

        string target = Path.Combine(localAppData, "CallRecording", "appsettings.json");
        if (File.Exists(target) || !File.Exists(legacyPath))
        {
            return new Resolution(target, false, null);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(legacyPath, target, overwrite: false);
            return new Resolution(target, true, null);
        }
        catch (Exception ex)
        {
            // 迁移失败不阻断启动：新位置会由内置默认配置补出来
            return new Resolution(target, false, ex.Message);
        }
    }
}
