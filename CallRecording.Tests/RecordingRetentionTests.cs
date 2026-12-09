using System.IO;
using CallRecording.Services;
using Xunit;

namespace CallRecording.Tests;

/// <summary>录音保留策略：默认关闭；开启后按天/容量删除，但永远保留最新 N 个。</summary>
public class RecordingRetentionTests : IDisposable
{
    private readonly string _directory;

    public RecordingRetentionTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "CallRecording.Retention", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    private string CreateFile(string name, DateTime lastWriteUtc, int length = 1024)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, new byte[length]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    [Fact]
    public void Apply_Disabled_DoesNothing()
    {
        CreateFile("a_通话录音.mp3", DateTime.UtcNow.AddDays(-30));

        RetentionResult result = RecordingRetentionService.Apply(_directory, 0, 0, 0);

        Assert.Equal(0, result.DeletedByAge);
        Assert.Equal(0, result.DeletedBySize);
        Assert.Single(Directory.GetFiles(_directory, "*通话录音*"));
    }

    [Fact]
    public void Apply_ByAge_KeepsMinimumNewest()
    {
        DateTime now = DateTime.UtcNow;
        CreateFile("old1_通话录音.mp3", now.AddDays(-10));
        CreateFile("old2_通话录音.mp3", now.AddDays(-9));
        CreateFile("new1_通话录音.mp3", now.AddDays(-1));
        CreateFile("new2_通话录音.mp3", now.AddHours(-1));

        RetentionResult result = RecordingRetentionService.Apply(_directory, 2, 0, 1, now);

        Assert.Equal(2, result.DeletedByAge);
        string[] remaining = Directory.GetFiles(_directory, "*通话录音*");
        Assert.Equal(2, remaining.Length);
        Assert.Contains(remaining, path => Path.GetFileName(path).StartsWith("new2"));
    }

    [Fact]
    public void Apply_BySize_DeletesOldestButKeepsMinimum()
    {
        DateTime now = DateTime.UtcNow;
        CreateFile("old_通话录音.mp3", now.AddDays(-3), 1024 * 1024);
        CreateFile("mid_通话录音.mp3", now.AddDays(-2), 1024 * 1024);
        CreateFile("new_通话录音.mp3", now.AddDays(-1), 1024 * 1024);

        RetentionResult result = RecordingRetentionService.Apply(_directory, 0, 2 * 1024 * 1024, 1, now);

        Assert.Equal(1, result.DeletedBySize);
        Assert.Equal(2, Directory.GetFiles(_directory, "*通话录音*").Length);
    }

    [Fact]
    public void Apply_IgnoresNonRecordingFiles()
    {
        string other = CreateFile("notes.txt", DateTime.UtcNow.AddDays(-30));

        RecordingRetentionService.Apply(_directory, 1, 0, 0, DateTime.UtcNow);

        Assert.True(File.Exists(other));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}
