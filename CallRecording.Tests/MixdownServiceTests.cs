using System.IO;
using CallRecording.Models;
using CallRecording.Services;
using NAudio.Wave;
using Xunit;

namespace CallRecording.Tests;

/// <summary>
/// 收尾写文件必须是原子的：编码失败不能留下半截目标文件或 .partial 残留。
/// </summary>
public class MixdownServiceTests : IDisposable
{
    private readonly string _directory;

    public MixdownServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "CallRecording.Mixdown", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void WriteProviderAtomic_ValidAudio_CreatesTargetWithoutPartial()
    {
        string target = Path.Combine(_directory, "ok.wav");
        // 1 秒 48k/双声道，读完后返回 0，避免使用无限信号源把 WAV 写到超限
        var finite = new FiniteSampleProvider(48000 * 2);

        MixdownService.WriteProviderAtomic(finite, target, Recorder.AudioFormat.WAV);

        Assert.True(File.Exists(target));
        Assert.True(new FileInfo(target).Length > 64);
        Assert.False(File.Exists(target + ".partial"));
    }

    [Fact]
    public void WriteProviderAtomic_NoAudio_ThrowsAndLeavesNothing()
    {
        string target = Path.Combine(_directory, "empty.wav");
        var empty = new EmptySampleProvider();

        Assert.ThrowsAny<IOException>(() =>
            MixdownService.WriteProviderAtomic(empty, target, Recorder.AudioFormat.WAV));

        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [Fact]
    public void HasAudio_RequiresMoreThanWaveHeader()
    {
        string file = Path.Combine(_directory, "tiny.wav");
        File.WriteAllBytes(file, new byte[64]);

        Assert.False(MixdownService.HasAudio(file));
    }

    private sealed class EmptySampleProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public int Read(float[] buffer, int offset, int count) => 0;
    }

    private sealed class FiniteSampleProvider : ISampleProvider
    {
        private int _remainingSamples;

        public FiniteSampleProvider(int totalSamples)
        {
            _remainingSamples = totalSamples;
        }

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            if (_remainingSamples <= 0) return 0;

            int toWrite = Math.Min(count, _remainingSamples);
            Array.Clear(buffer, offset, toWrite);
            _remainingSamples -= toWrite;
            return toWrite;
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
        }
    }
}
