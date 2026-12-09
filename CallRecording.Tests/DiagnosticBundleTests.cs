using CallRecording.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CallRecording.Tests;

/// <summary>诊断包配置脱敏：反馈材料里不能带设备码/用户名/授权键。</summary>
public class DiagnosticBundleTests
{
    [Fact]
    public void SanitizeConfig_RemovesSensitiveKeys_AndKeepsDiagnosticKeys()
    {
        const string json = """
        {
          "User": "machine-user",
          "Device_code": "device-code",
          "ComputerUserName": "alice",
          "Skey": "secret",
          "OutputDirectory": "D:\\Recordings",
          "音频格式": "MP3"
        }
        """;

        string sanitized = DiagnosticBundleService.SanitizeConfig(json);
        JObject config = JObject.Parse(sanitized);

        Assert.Null(config["User"]);
        Assert.Null(config["Device_code"]);
        Assert.Null(config["ComputerUserName"]);
        Assert.Null(config["Skey"]);
        Assert.Equal("D:\\Recordings", config["OutputDirectory"]?.ToString());
        Assert.Equal("MP3", config["音频格式"]?.ToString());
    }

    [Fact]
    public void SanitizeConfig_InvalidJson_ReturnsEmptyObject()
    {
        Assert.Equal("{}", DiagnosticBundleService.SanitizeConfig("not-json"));
    }
}
