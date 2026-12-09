using MySharedProject.Model;

namespace CallRecording.Models;

/// <summary>
/// 配置读取的统一入口。原来 RecordingService / Recorder / MainViewModel 各写了一份
/// GetIntSetting/GetBoolSetting，语义虽然一样，但改动时容易只改一处。
/// 这里集中处理 "NULL" 哨兵、非法值和异常回落。
/// </summary>
public static class SettingsReader
{
    public static string GetString(string key, string fallback = "")
    {
        try
        {
            string raw = ConfigurationHelper.GetSetting(key);
            return string.IsNullOrEmpty(raw) || raw == "NULL" ? fallback : raw;
        }
        catch
        {
            return fallback;
        }
    }

    public static int GetInt(string key, int fallback)
    {
        try
        {
            string raw = ConfigurationHelper.GetSetting(key);
            return int.TryParse(raw, out int value) && value >= 0 ? value : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public static bool GetBool(string key, bool fallback)
    {
        try
        {
            string raw = ConfigurationHelper.GetSetting(key);
            return bool.TryParse(raw, out bool value) ? value : fallback;
        }
        catch
        {
            return fallback;
        }
    }
}
