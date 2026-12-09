using System.IO;
using CallRecording.Models;
using NAudio.Lame;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CallRecording.Services;

/// <summary>一条待保留的独立音轨（只包含混音器需要的普通值，不持有采集对象）。</summary>
public sealed record MixdownTrack(string TempPath, string FinalPath, string Label);

/// <summary>
/// 收尾混音/转码：把多轨临时 WAV 合成最终文件，或按配置保留独立音轨。
/// 从 Recorder 中拆出来，设备采集与恢复逻辑仍留在 Recorder；
/// 这里只做纯文件/编码工作，便于单独测试和复用。
/// </summary>
public static class MixdownService
{
    /// <summary>
    /// 把多轨临时 WAV 混成最终文件。先写 .partial，确认有内容后再原子重命名。
    /// </summary>
    public static void BuildMixedFile(
        IReadOnlyList<string> tempPaths,
        string mixedPath,
        int attachedTracks,
        Recorder.AudioFormat format,
        string softwareName,
        Logms logms)
    {
        var readers = new List<WaveFileReader>();
        try
        {
            foreach (string path in tempPaths) readers.Add(new WaveFileReader(path));

            int targetRate = readers.Max(r => r.WaveFormat.SampleRate);
            int targetChannels = Math.Min(2, Math.Max(1, readers.Max(r => r.WaveFormat.Channels)));
            // 路数越多单路音量越低，避免叠加削波
            float perTrack = Math.Min(0.7f, Math.Max(0.25f, 1.4f / readers.Count));

            logms.LogDetail(
                $"混音目标格式: {targetRate}Hz/{targetChannels}声道, 输入路数={readers.Count}, 单路音量={perTrack:F2}",
                softwareName);

            if (readers.Count == 1)
            {
                // 只有一条轨：不做衰减，直接转码。
                // 但 >2 声道必须先下混：MP3(LAME) 根本不接受多于 2 声道，
                // 5.1/7.1 扬声器或多声道声卡上“单轨”也会走到这里。
                ISampleProvider single = readers[0].ToSampleProvider();
                if (single.WaveFormat.Channels > 2)
                    single = new DownmixSampleProvider(single, 2);
                WriteProviderAtomic(single, mixedPath, format);
            }
            else
            {
                var providers = readers
                    .Select(r => Normalize(r.ToSampleProvider(), targetRate, targetChannels, perTrack))
                    .ToArray();
                // 绝不能设 ReadFully=true：那样 MixingSampleProvider 会把已结束的输入当静音继续填满，
                // 永不返回 0，落盘循环会一直写到 "WAV file too large"。默认 false 才能在所有轨读完时结束。
                var mixer = new MixingSampleProvider(providers);
                WriteProviderAtomic(mixer, mixedPath, format);
            }

            logms.LogMessage(
                $"录音文件已保存: {mixedPath}" +
                (attachedTracks > 0 ? "" : "（本次仅包含麦克风(本端)声音）"),
                softwareName);
        }
        finally
        {
            foreach (WaveFileReader reader in readers) reader.Dispose();
        }
    }

    /// <summary>
    /// 把各条临时 WAV 转成用户选择的格式保留下来。
    /// 只有转码成功的轨才删除临时文件：编码失败时临时 wav 是唯一副本，删掉就等于把整通录音丢了。
    /// </summary>
    public static void PreserveTrackFiles(
        IReadOnlyList<MixdownTrack> tracks,
        IReadOnlyList<MixdownTrack> allTracks,
        Recorder.AudioFormat format,
        string softwareName,
        Logms logms)
    {
        var kept = new List<string>();
        var failed = new List<string>();

        foreach (MixdownTrack track in tracks)
        {
            if (!HasAudio(track.TempPath)) continue;
            try
            {
                using (var reader = new WaveFileReader(track.TempPath))
                {
                    ISampleProvider provider = reader.ToSampleProvider();
                    // MP3 只接受 1/2 声道；保留独立文件同样要能处理 5.1/7.1 这类端点
                    if (provider.WaveFormat.Channels > 2)
                        provider = new DownmixSampleProvider(provider, 2);
                    WriteProviderAtomic(provider, track.FinalPath, format);
                }

                kept.Add(Path.GetFileName(track.FinalPath));
                // 必须等 reader 释放后再删：Windows 上文件还被读句柄占着时删除会失败
                DeleteFileSafe(track.TempPath);
            }
            catch (Exception ex)
            {
                failed.Add(track.TempPath);
                logms.LogWarning(
                    $"保留{track.Label}独立文件失败: {ex.Message}；临时文件已保留：{track.TempPath}",
                    softwareName);
            }
        }

        // 没有内容（只有 WAV 头）的轨没有保留价值，直接清掉。
        // 按临时路径比较，避免 record 的值相等语义把“另一条同值轨”误判成已保留。
        var keepPaths = tracks.Select(track => track.TempPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (MixdownTrack track in allTracks)
        {
            if (!keepPaths.Contains(track.TempPath)) DeleteFileSafe(track.TempPath);
        }

        if (kept.Count > 0)
            logms.LogMessage($"已保留独立录音文件: {string.Join(", ", kept)}", softwareName);
        if (failed.Count > 0)
            logms.LogWarning(
                $"有 {failed.Count} 条临时音轨转码失败，已原样保留（可手动改扩展名或用其他工具转换）：" +
                string.Join(", ", failed.Select(Path.GetFileName)),
                softwareName);
    }

    /// <summary>
    /// 原子写最终文件：先写 .partial，确认有内容后再重命名成目标文件。
    /// 这样编码中途失败不会留下一个“看起来存在、其实半截”的录音文件。
    /// </summary>
    public static void WriteProviderAtomic(ISampleProvider provider, string filePath, Recorder.AudioFormat format)
    {
        string partial = filePath + ".partial";
        try
        {
            WriteProvider(provider, partial, format);
            if (!HasAudio(partial))
                throw new IOException("输出文件没有有效音频内容");

            File.Move(partial, filePath, overwrite: true);
        }
        finally
        {
            DeleteFileSafe(partial);
        }
    }

    /// <summary>把一路音频写成最终文件：WAV 用 16bit PCM，MP3 用 LAME</summary>
    public static void WriteProvider(ISampleProvider provider, string filePath, Recorder.AudioFormat format)
    {
        if (format == Recorder.AudioFormat.WAV)
        {
            WaveFileWriter.CreateWaveFile16(filePath, provider);
            return;
        }

        var pcm16 = new SampleToWaveProvider16(provider);
        using var writer = new LameMP3FileWriter(filePath, pcm16.WaveFormat, LAMEPreset.STANDARD);
        Pump(pcm16, writer);
    }

    /// <summary>NAudio 2.2.1 没有公开的 provider→stream 拷贝扩展，这里自己泵</summary>
    private static void Pump(IWaveProvider source, Stream target)
    {
        int chunk = Math.Max(source.WaveFormat.AverageBytesPerSecond, 1);
        var buffer = new byte[chunk];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            target.Write(buffer, 0, read);
        }
    }

    public static bool HasAudio(string? path)
    {
        try
        {
            // WAV 头部就占约 44 字节，只有头说明一个样本都没写进来
            return !string.IsNullOrEmpty(path) && File.Exists(path) && new FileInfo(path).Length > 64;
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteFileSafe(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;

        for (int i = 0; i < 3; i++)
        {
            try
            {
                File.Delete(filePath);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>采样率/声道统一 + 音量，保证 MixingSampleProvider 各输入格式一致</summary>
    private static ISampleProvider Normalize(ISampleProvider provider, int rate, int channels, float volume)
    {
        if (provider.WaveFormat.SampleRate != rate)
            provider = new WdlResamplingSampleProvider(provider, rate);

        int from = provider.WaveFormat.Channels;
        if (from != channels)
        {
            if (from == 1 && channels == 2)
                provider = new MonoToStereoSampleProvider(provider);
            else if (from == 2 && channels == 1)
                provider = new StereoToMonoSampleProvider(provider);
            else if (from > channels)
                // 4/6/8 声道（5.1/7.1、多声道声卡/麦克风阵列）：平均下混。
                // 以前这里直接抛异常，导致整段混音失败并回退到“分别保留”。
                provider = new DownmixSampleProvider(provider, channels);
            else
                throw new NotSupportedException($"不支持从 {from} 声道转换到 {channels} 声道");
        }

        return new VolumeSampleProvider(provider) { Volume = volume };
    }

    /// <summary>
    /// 把任意声道数下混到 1/2 声道。5.1/7.1 扬声器、4 声道 USB 声卡、多声道麦克风阵列的
    /// 混音格式都会超过 2 声道，而 NAudio 自带只支持 1↔2 的转换、LAME 也只接受 1/2 声道。
    /// 这里按“所有声道取平均”下混：单声道内容被上混到中置声道时也不会丢（输出为双声道同内容）。
    /// </summary>
    private sealed class DownmixSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _from;
        private readonly int _to;
        private float[] _sourceBuffer = Array.Empty<float>();

        public DownmixSampleProvider(ISampleProvider source, int targetChannels)
        {
            _source = source;
            _from = Math.Max(1, source.WaveFormat.Channels);
            _to = Math.Max(1, Math.Min(2, targetChannels));
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, _to);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _to;
            if (frames <= 0) return 0;

            int needed = frames * _from;
            if (_sourceBuffer.Length < needed) _sourceBuffer = new float[needed];

            int read = _source.Read(_sourceBuffer, 0, needed);
            int sourceFrames = read / _from;
            if (sourceFrames <= 0) return 0;

            for (int i = 0; i < sourceFrames; i++)
            {
                int sourceBase = i * _from;
                float sum = 0;
                for (int c = 0; c < _from; c++) sum += _sourceBuffer[sourceBase + c];
                float value = sum / _from;

                int targetBase = offset + i * _to;
                for (int c = 0; c < _to; c++) buffer[targetBase + c] = value;
            }

            return sourceFrames * _to;
        }
    }
}
