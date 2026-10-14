using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CallRecording.Services;

/// <summary>
/// 一个音频端点的信息快照。全部为普通字符串/数值，读取完成后即可释放对应的 COM 对象，
/// 避免长时间持有 IMMDevice/IAudioClient 引用（蓝牙端点在协议切换时会被系统卸载重建）。
/// </summary>
public sealed class AudioEndpointInfo
{
    public string Id { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string DeviceName { get; set; } = "";
    /// <summary>设备实例路径，例如 {1}.BTHENUM\{0000110B-...}\7&amp;...；识别蓝牙的唯一可靠依据</summary>
    public string InstancePath { get; set; } = "";
    public DataFlow Flow { get; set; }
    public DeviceState State { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public int BitsPerSample { get; set; }
    public string Encoding { get; set; } = "";
    /// <summary>读取混音格式失败（设备不可用）时为 true，此时不应按该端点决策</summary>
    public bool FormatUnavailable { get; set; }

    public bool IsBluetooth => InstancePath.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
                               || InstancePath.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                               || InstancePath.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
                               || InstancePath.Contains("BTHPSM", StringComparison.OrdinalIgnoreCase);

    /// <summary>免提(HFP/HSP)端点：BTHHFENUM 或 Headset(1108)/Handsfree(111E) 服务 GUID</summary>
    public bool IsHandsFree => InstancePath.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                               || InstancePath.Contains("00001108", StringComparison.OrdinalIgnoreCase)
                               || InstancePath.Contains("0000111E", StringComparison.OrdinalIgnoreCase);

    /// <summary>A2DP 立体声播放端点：一旦 SCO 链路建立，系统会禁用/卸载它</summary>
    public bool IsA2dpStereoRender => Flow == DataFlow.Render
                                      && (InstancePath.Contains("0000110B", StringComparison.OrdinalIgnoreCase)
                                          || InstancePath.Contains("0000110A", StringComparison.OrdinalIgnoreCase));

    /// <summary>低速率单声道端点：典型为蓝牙免提麦克风（8k/16k 单声道）</summary>
    public bool IsLowRateMono => !FormatUnavailable && Channels == 1 && SampleRate <= 16000;

    public string FlowName => Flow == DataFlow.Render ? "播放" : "录制";

    public string MixDescription => FormatUnavailable
        ? "未知(设备不可用)"
        : $"{SampleRate}Hz/{Channels}声道/{BitsPerSample}bit/{Encoding}";

    public override string ToString() =>
        $"[{FlowName}] {FriendlyName} | 状态={State} | 混音格式={MixDescription} | 蓝牙={IsBluetooth} 免提={IsHandsFree} A2DP立体声={IsA2dpStereoRender} | 实例路径={InstancePath}";
}

/// <summary>
/// 音频端点扫描。识别蓝牙一律使用设备实例路径，不使用设备显示名——
/// 实际设备名常常是"耳机 (XXX)"这种不含任何蓝牙字样的形式，按名字匹配会稳定漏判。
/// </summary>
public static class AudioDeviceScanner
{
    // 实测：音频端点的属性存储里没有 PKEY_Device_InstanceId(78c34fc8#256)，
    // 但 PKEY_Device_ControllerDeviceId(b3f8fa53...#2) 存放的就是设备实例路径。
    private static readonly PropertyKey InstancePathKey =
        new PropertyKey(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);

    private static readonly PropertyKey DeviceInstanceIdKey =
        new PropertyKey(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);

    /// <summary>按角色取默认端点；系统没有对应设备时返回 null（不抛异常）</summary>
    public static MMDevice? OpenDefault(DataFlow flow, Role role)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(flow, role);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取端点属性快照。不会激活 IAudioClient（除取混音格式外），失败字段留空。</summary>
    public static AudioEndpointInfo Describe(MMDevice? device)
    {
        var info = new AudioEndpointInfo();
        if (device == null) return info;

        info.Flow = SafeGet(() => device.DataFlow);
        info.State = SafeGet(() => device.State);
        info.FriendlyName = SafeGet(() => device.FriendlyName, "(名称读取失败)");
        info.DeviceName = SafeGet(() => device.DeviceFriendlyName, "");
        info.Id = SafeGet(() => device.ID, "");
        info.InstancePath = ReadInstancePath(device);

        try
        {
            WaveFormat mix = device.AudioClient.MixFormat;
            info.SampleRate = mix.SampleRate;
            info.Channels = mix.Channels;
            info.BitsPerSample = mix.BitsPerSample;
            info.Encoding = mix.Encoding.ToString();
        }
        catch
        {
            info.FormatUnavailable = true;
        }

        return info;
    }

    private static string ReadInstancePath(MMDevice device)
    {
        foreach (var key in new[] { InstancePathKey, DeviceInstanceIdKey })
        {
            try
            {
                var store = device.Properties;
                if (!store.Contains(key)) continue;
                if (store[key].Value is string s && !string.IsNullOrWhiteSpace(s)) return s;
            }
            catch
            {
                // 换下一个键
            }
        }

        return "";
    }

    /// <summary>
    /// 判断"本次录音是否会触发蓝牙 A2DP→免提 切换"：
    /// 录制端点属于蓝牙（或呈低速率单声道的免提特征），且播放端点是 A2DP 立体声。
    /// </summary>
    public static bool WillSwitchProfile(AudioEndpointInfo? render, AudioEndpointInfo? capture)
    {
        bool captureIsBtMic = (capture != null && capture.IsBluetooth) || (capture != null && capture.IsLowRateMono);
        bool renderIsA2dp = render != null && (render.IsA2dpStereoRender || (render.IsBluetooth && render.Channels >= 2));
        return captureIsBtMic && renderIsA2dp;
    }

    /// <summary>全部端点快照，仅在 Debug 日志等级下调用（端点多时耗时以秒计）</summary>
    public static List<AudioEndpointInfo> SnapshotAll()
    {
        var list = new List<AudioEndpointInfo>();
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
            {
                var collection = enumerator.EnumerateAudioEndPoints(flow, DeviceState.All);
                if (collection == null) continue;
                for (int i = 0; i < collection.Count; i++)
                {
                    MMDevice? device = null;
                    try
                    {
                        device = collection[i];
                        list.Add(Describe(device));
                    }
                    catch
                    {
                        // 单个端点读取失败不影响整体
                    }
                    finally
                    {
                        device?.Dispose();
                    }
                }
            }
        }
        catch
        {
            // 枚举失败返回已取到的部分
        }
        finally
        {
            enumerator?.Dispose();
        }

        return list;
    }

    private static T SafeGet<T>(Func<T> reader, T fallback = default!)
    {
        try
        {
            return reader();
        }
        catch
        {
            return fallback;
        }
    }
}
