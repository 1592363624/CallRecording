using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using MySharedProject.Model;
using Xunit;

namespace CallRecording.Tests;

/// <summary>
/// 配置读写核心约束：
/// 1. 读缺失键不能产生写盘副作用（旧实现的 GetSetting 会直接把 "NULL" 写进文件）；
/// 2. 写入必须原子落盘，并保留 .bak；
/// 3. 并发写入不能丢键、不能写出非法 JSON。
/// </summary>
public class ConfigurationHelperTests : IDisposable
{
    private readonly string _directory;
    private readonly string _file;

    public ConfigurationHelperTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "CallRecording.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, "appsettings.json");
        File.WriteAllText(_file, "{\"OutputDirectory\":\"Recordings/\"}");
        ConfigurationHelper.ConfigurePath(_file);
    }

    [Fact]
    public void GetSetting_MissingKey_DoesNotWriteFile()
    {
        string before = File.ReadAllText(_file);

        string value = ConfigurationHelper.GetSetting("不存在的键");

        Assert.Equal("NULL", value);
        Assert.Equal(before, File.ReadAllText(_file));
    }

    [Fact]
    public void SetSetting_PersistsValueAtomically()
    {
        ConfigurationHelper.SetSetting("音频格式", "WAV");
        ConfigurationHelper.SetSetting("音频格式", "MP3");

        Assert.Equal("MP3", ConfigurationHelper.GetSetting("音频格式"));
        Assert.True(File.Exists(_file + ".bak"));

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_file));
        Assert.Equal("MP3", document.RootElement.GetProperty("音频格式").GetString());
    }

    [Fact]
    public void SetSetting_ConcurrentWrites_KeepEveryKey()
    {
        const int count = 100;

        Parallel.For(0, count, i => ConfigurationHelper.SetSetting($"并发键{i}", i.ToString()));

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_file));
        for (int i = 0; i < count; i++)
        {
            Assert.True(document.RootElement.TryGetProperty($"并发键{i}", out JsonElement value));
            Assert.Equal(i.ToString(), value.GetString());
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // 测试清理失败不影响结果
        }
    }
}
