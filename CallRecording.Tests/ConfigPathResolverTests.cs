using System.IO;
using CallRecording.Services;
using Xunit;

namespace CallRecording.Tests;

/// <summary>配置路径决策：环境变量/便携模式优先，旧 C:\Shell 配置只迁移一次。</summary>
public class ConfigPathResolverTests : IDisposable
{
    private readonly string _root;

    public ConfigPathResolverTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "CallRecording.ConfigPath", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void Resolve_EnvironmentOverride_Wins()
    {
        string overridePath = Path.Combine(_root, "custom", "settings.json");

        ConfigPathResolver.Resolution result = ConfigPathResolver.Resolve(
            overridePath,
            Path.Combine(_root, "exe"),
            Path.Combine(_root, "local"),
            Path.Combine(_root, "legacy.json"));

        Assert.Equal(Path.GetFullPath(overridePath), result.ConfigPath);
        Assert.False(result.Migrated);
    }

    [Fact]
    public void Resolve_PortableFlag_UsesExeDirectory()
    {
        string exe = Path.Combine(_root, "exe");
        Directory.CreateDirectory(exe);
        File.WriteAllText(Path.Combine(exe, "portable.flag"), "");

        ConfigPathResolver.Resolution result = ConfigPathResolver.Resolve(
            null, exe, Path.Combine(_root, "local"), Path.Combine(_root, "legacy.json"));

        Assert.Equal(Path.Combine(exe, "appsettings.json"), result.ConfigPath);
    }

    [Fact]
    public void Resolve_MigratesLegacyOnce()
    {
        string legacy = Path.Combine(_root, "legacy.json");
        File.WriteAllText(legacy, "{\"a\":1}");
        string local = Path.Combine(_root, "local");

        ConfigPathResolver.Resolution first = ConfigPathResolver.Resolve(null, Path.Combine(_root, "exe"), local, legacy);
        Assert.True(first.Migrated);
        Assert.True(File.Exists(first.ConfigPath));
        Assert.Equal("{\"a\":1}", File.ReadAllText(first.ConfigPath));

        ConfigPathResolver.Resolution second = ConfigPathResolver.Resolve(null, Path.Combine(_root, "exe"), local, legacy);
        Assert.False(second.Migrated);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }
}
