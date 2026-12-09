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

    public bool IsBluetooth => IsBluetoothPath(InstancePath);

    /// <summary>识别蓝牙只看设备实例路径，显示名常常是"耳机 (XXX)"这种不含蓝牙字样的形式</summary>
    public static bool IsBluetoothPath(string? instancePath) =>
        !string.IsNullOrEmpty(instancePath)
        && (instancePath.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
            || instancePath.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
            || instancePath.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
            || instancePath.Contains("BTHPSM", StringComparison.OrdinalIgnoreCase));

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
/// 一次"等默认端点"的结果。把"有没有端点"和"端点能不能激活"分开记，
/// 因为恢复逻辑要据此决定是继续等系统事件，还是别再敲这门。
/// </summary>
public sealed class EndpointWaitResult
{
    /// <summary>成功时由调用方负责释放；失败时为 null</summary>
    public MMDevice? Device;
    /// <summary>该角色当前是否存在默认端点</summary>
    public bool Exists;
    /// <summary>是否拿到了可直接用的端点</summary>
    public bool Activated;
    /// <summary>轮询轮数</summary>
    public int Rounds;
    /// <summary>真正 Activate 过几次（受 maxActivations 约束）</summary>
    public int Activations;
    public string LastError = "";
    /// <summary>
    /// 等待期间看到的那个默认端点的显示名。回切后台时系统默认指针常常还指着已被销毁的旧端点，
    /// 但同一个物理设备会以新的端点 ID 重新出现在活动列表里、名字不变——
    /// 这个字段就是拿去找"同一台设备的新一代端点"的线索。
    /// </summary>
    public string LastDeviceName = "";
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
        return OpenDefault(flow, role, out _);
    }

    /// <summary>
    /// 按角色取默认端点，并把失败原因带出来。
    /// 0x80070490(找不到元素) 是"这个角色当前根本没有默认设备"——蓝牙免提回切过程中会短暂出现，
    /// 必须能被区分出来，否则日志里只剩一句"未找到设备"，没法判断是压根没插还是正在重建。
    /// </summary>
    public static MMDevice? OpenDefault(DataFlow flow, Role role, out string? error)
    {
        error = null;
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(flow, role);
            enumerator.Dispose();
            return device;
        }
        catch (Exception ex)
        {
            error = DescribeComError(ex);
            try
            {
                enumerator?.Dispose();
            }
            catch
            {
            }

            return null;
        }
    }

    /// <summary>
    /// 等待某个角色的默认端点出现并可激活。
    /// 蓝牙协议切换 / 多点回切时端点会被销毁重建，一次性的 GetDefaultAudioEndpoint 正好撞在
    /// 空窗期上（用户截图里那次录音启动失败就是这个）。这里轮询到超时为止，
    /// 每轮把真实失败原因回调出去，方便日志还原时间线。
    ///
    /// 轮询分两种代价，必须分开：
    /// - "这个角色到底有没有默认端点" 用 HasDefaultAudioEndpoint 问，不激活任何音频客户端；
    /// - "端点在不在、能不能用" 才真的 Activate 一次，而且整段等待里最多只试 maxActivations 次。
    /// 早期版本每 300ms 就 Activate 一次，等于对着一台正被手机占用的蓝牙免提端点反复敲门——
    /// 那正是会把通话搞坏的动作，次数必须被硬约束住。
    /// </summary>
    public static EndpointWaitResult WaitForDefault(
        DataFlow flow, Role role, int timeoutMs, int pollMs,
        Action<string>? onAttempt = null, Func<bool>? shouldAbort = null, int maxActivations = 3)
    {
        var result = new EndpointWaitResult();
        long start = Environment.TickCount64;

        while (true)
        {
            if (shouldAbort?.Invoke() == true)
            {
                result.LastError = "会话已结束，提前停止等待";
                return result;
            }

            result.Rounds++;
            result.Exists = HasDefault(flow, role);

            if (result.Exists)
            {
                MMDevice? device = OpenDefault(flow, role, out string? error);
                if (device != null)
                {
                    result.LastDeviceName = SafeName(device);
                    // 走到这里已经真的 Activate 过一次音频客户端了，成功失败都要记账
                    result.Activations++;
                    if (Activatable(device))
                    {
                        result.Device = device;
                        result.Activated = true;
                        if (result.Rounds > 1)
                            onAttempt?.Invoke($"第{result.Rounds}轮取得可用端点: {SafeName(device)}");
                        return result;
                    }

                    result.LastError = "端点已注册但无法激活(正在重建)";
                    device.Dispose();
                }
                else
                {
                    result.Activations++;
                    result.LastError = error ?? "GetDefaultAudioEndpoint 失败";
                }

                onAttempt?.Invoke($"第{result.Rounds}轮: {result.LastError}");

                // 激活次数用尽就不要再敲了，交给系统事件或下一次会话
                if (result.Activations >= maxActivations) return result;
            }
            else
            {
                result.LastError = "该角色当前没有默认端点";
                onAttempt?.Invoke($"第{result.Rounds}轮: {result.LastError}");
            }

            long elapsed = Environment.TickCount64 - start;
            if (elapsed >= timeoutMs) return result;

            // 连端点都没有的时候轮询更慢：这段时间该由默认设备变更事件来推进，而不是高频轮询
            Thread.Sleep(Math.Max(50, result.Exists ? pollMs : pollMs * 3));
        }
    }

    /// <summary>该角色是否存在默认端点。只问不激活，可以安全地高频轮询。</summary>
    public static bool HasDefault(DataFlow flow, Role role)
    {
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            return enumerator.HasDefaultAudioEndpoint(flow, role);
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                enumerator?.Dispose();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 在默认端点缺失/不可用时，找一个当前处于活动状态、且能激活的同类型端点。
    /// 只在用户显式打开「端点丢失时改用其他录音设备」时使用：宁可录到别的麦克风，也不要整段录不上。
    /// </summary>
    public static MMDevice? FindActiveAlternative(DataFlow flow, string? excludeDeviceId)
    {
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var collection = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            for (int i = 0; collection != null && i < collection.Count; i++)
            {
                MMDevice? device = null;
                try
                {
                    device = collection[i];
                    if (device == null) continue;
                    if (!string.IsNullOrEmpty(excludeDeviceId) && device.ID == excludeDeviceId)
                    {
                        device.Dispose();
                        continue;
                    }

                    if (!Activatable(device))
                    {
                        device.Dispose();
                        continue;
                    }

                    return device;
                }
                catch
                {
                    device?.Dispose();
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            enumerator?.Dispose();
        }
    }

    /// <summary>
    /// 判定某个端点 ID 现在的真实处境。三种情况必须分清，因为处置方式完全不同：
    /// - "已不存在"：拿 ID 去 GetDevice 直接 0x80070490(找不到元素)。端点已被系统销毁。
    ///   多点回切后如果"默认设备"指针还指着这个死 ID，就是能一直坏到重启的状态——
    ///   指针存在系统里，所以关掉软件重开、蓝牙断开重连都改不动它。
    /// - "不可用"：设备还在，但当前状态激活不了(0x88890004 一类)，通常几百毫秒后会自己恢复。
    /// - "可用"：正常。
    /// </summary>
    public static string ClassifyEndpoint(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return "无ID";

        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(deviceId);
            if (device == null) return "已不存在";

            DeviceState state = device.State;
            try
            {
                _ = device.AudioClient.MixFormat;
                return $"可用({state})";
            }
            catch (Exception ex)
            {
                return $"不可用({state}, {DescribeComError(ex)})";
            }
        }
        catch (Exception ex)
        {
            return "已不存在(" + DescribeComError(ex) + ")";
        }
        finally
        {
            try { device?.Dispose(); } catch { }
            try { enumerator?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 按显示名在当前活动的录制端点里找同一台设备的新一代端点。
    /// 蓝牙多点回切后的典型状态是：默认指针指向已被销毁的旧 ID（取它直接 0x80070490），
    /// 但耳机本身已经回到电脑上，以新 ID、同样的名字重新出现在活动列表里。
    /// 这种情况下"换一台设备"是错的，"找回同一台设备的新端点"才是对的。
    /// </summary>
    public static MMDevice? FindReplacementByName(DataFlow flow, string? friendlyName) =>
        FindReplacementEndpoint(flow, null, friendlyName);

    /// <summary>
    /// 默认指针失效后找回"同一台设备重建出来的新端点"。两级判据，优先按物理设备：
    /// 1. 设备名（DeviceFriendlyName）——蓝牙回切后端点 GUID 一定会换，显示名也可能从
    ///    "耳机 (X)"变成"麦克风 (X)"，但设备名跟着蓝牙设备走，最稳；关掉软件重开之后
    ///    也还能用，因为它是能存盘的。生产日志里"耳机 (Mi Air 2 Pro)"播放和录制两头
    ///    报的是同一个设备名，就是靠这一级判据找回的。
    /// 2. 端点显示名——设备名读不到时的兜底，等同旧行为。
    /// 只认 Active 且真能激活的端点，宁可找不到也不要把采集挂到一台已经不存在的设备上。
    /// </summary>
    public static MMDevice? FindReplacementEndpoint(DataFlow flow, string? deviceName, string? friendlyName) =>
        FindEndpoint(flow, deviceName, friendlyName, preferExactName: false);

    /// <summary>
    /// 用户显式指定的优先录音设备：端点显示名优先、物理设备名兜底。
    /// 同一物理设备常有多个采集端点（麦克风/立体声混音/线路输入），只按设备名找
    /// 会稳定选中枚举顺序里的第一个，可能不是用户选的那一路；蓝牙回切后端点名变了，
    /// 再靠物理设备名找回重建后的新端点。
    /// </summary>
    public static MMDevice? FindPreferredEndpoint(DataFlow flow, string? deviceName, string? friendlyName) =>
        FindEndpoint(flow, deviceName, friendlyName, preferExactName: true);

    private static MMDevice? FindEndpoint(DataFlow flow, string? deviceName, string? friendlyName, bool preferExactName)
    {
        string wantDevice = (deviceName ?? "").Trim();
        string wantName = (friendlyName ?? "").Trim();
        if (wantDevice.Length == 0 && wantName.Length == 0) return null;

        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var collection = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);

            MMDevice? byDevice = null;
            MMDevice? byName = null;
            for (int i = 0; collection != null && i < collection.Count; i++)
            {
                MMDevice? device = null;
                try
                {
                    device = collection[i];
                    if (device == null) continue;

                    string dev = SafeDeviceName(device);
                    string name = SafeName(device);

                    bool deviceHit = wantDevice.Length > 0
                                     && string.Equals(dev, wantDevice, StringComparison.OrdinalIgnoreCase);
                    bool nameHit = wantName.Length > 0
                                   && string.Equals(name, wantName, StringComparison.OrdinalIgnoreCase);

                    if (!deviceHit && !nameHit)
                    {
                        device.Dispose();
                        continue;
                    }

                    if (!Activatable(device))
                    {
                        device.Dispose();
                        continue;
                    }

                    if (deviceHit && byDevice == null)
                    {
                        byDevice = device;
                        continue;
                    }

                    if (nameHit && byName == null)
                    {
                        byName = device;
                        continue;
                    }

                    device.Dispose();
                }
                catch
                {
                    device?.Dispose();
                }
            }

            // 两级都命中过时，落选那个别留着（NAudio 的集合不能 Dispose，否则会把返回的端点一起放掉）
            if (byDevice != null && byName != null && !ReferenceEquals(byDevice, byName))
            {
                try
                {
                    if (preferExactName) byDevice.Dispose();
                    else byName.Dispose();
                }
                catch
                {
                }
            }

            return preferExactName ? (byName ?? byDevice) : (byDevice ?? byName);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { enumerator?.Dispose(); } catch { }
        }
    }

    /// <summary>设备名（不是端点显示名）；读不到返回空串</summary>
    public static string SafeDeviceName(MMDevice device)
    {
        try
        {
            return device.DeviceFriendlyName?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 失败诊断的第二问：活动清单里没有它，不等于这台设备不在系统里。
    /// 蓝牙免提麦克风被手机占走时通常就是停在 Unplugged/NotPresent —— 跟"默认指针没跟上但设备已回来"
    /// 是两件处置完全相反的事，只给活动清单分不出来。这里只列未激活端点里的蓝牙项，控制耗时和日志长度。
    /// </summary>
    public static string InactiveBluetoothInventory(DataFlow flow)
    {
        const DeviceState inactive = DeviceState.NotPresent | DeviceState.Unplugged | DeviceState.Disabled;
        var lines = new List<string>();
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var collection = enumerator.EnumerateAudioEndPoints(flow, inactive);
            for (int i = 0; collection != null && i < collection.Count && lines.Count < 6; i++)
            {
                MMDevice? device = null;
                try
                {
                    device = collection[i];
                    if (device == null) continue;
                    var info = Describe(device);
                    if (!info.IsBluetooth) continue;
                    lines.Add($"{info.FriendlyName} 状态={info.State} 免提={info.IsHandsFree} 格式={info.MixDescription}");
                }
                catch
                {
                    // 读不到的跳过，不影响诊断
                }
                finally
                {
                    device?.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add("(枚举失败: " + DescribeComError(ex) + ")");
        }
        finally
        {
            try { enumerator?.Dispose(); } catch { }
        }

        return lines.Count == 0 ? "系统里连未激活的蓝牙录音端点都没有(设备真的不在电脑上)" : string.Join("; ", lines);
    }

    /// <summary>
    /// 当前"活动"的同类型端点清单，压成一行一个。只枚举 Active，所以很快
    /// （全量枚举 51 个端点要 3 秒左右，那种只能留在 Debug 等级下做）。
    /// 排查"默认设备指向已销毁端点"时必须有这份清单：它回答的是
    /// "那台设备到底有没有以另一个名字/新 ID 回到电脑上"——没有这一行，
    /// 日志只能告诉你设备没了，说不出来它其实已经回来了。
    /// </summary>
    public static string ActiveInventory(DataFlow flow)
    {
        var lines = new List<string>();
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var collection = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            for (int i = 0; collection != null && i < collection.Count; i++)
            {
                MMDevice? device = null;
                try
                {
                    device = collection[i];
                    if (device == null) continue;
                    var info = Describe(device);
                    lines.Add($"{info.FriendlyName} [{info.MixDescription}] 蓝牙={info.IsBluetooth} " +
                              $"免提={info.IsHandsFree} 可激活={Activatable(device)}");
                }
                catch (Exception ex)
                {
                    lines.Add("(读取失败: " + DescribeComError(ex) + ")");
                }
                finally
                {
                    device?.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add("(枚举失败: " + DescribeComError(ex) + ")");
        }
        finally
        {
            try { enumerator?.Dispose(); } catch { }
        }

        return lines.Count == 0 ? "(无活动端点)" : string.Join("; ", lines);
    }

    /// <summary>
    /// 默认端点上此刻有哪些音频会话、分别属于哪个进程。
    /// 这一行回答的是现场最难查的一半：蓝牙回切后"助手和微信冲突"，到底是端点没回到电脑，
    /// 还是端点回来了但被通话软件占着——这两种处置完全不同，而只看"录不到声音"分不出来。
    /// 只读、即用即丢（绝不长期持有 COM 引用）；任何异常都只返回一行说明，
    /// 诊断绝不能把录音本身搞坏。
    /// </summary>
    public static string EndpointSessions(DataFlow flow)
    {
        MMDevice? device = OpenDefault(flow, flow == DataFlow.Render ? Role.Multimedia : Role.Console);
        if (device == null) return "(默认端点不可用)";
        try
        {
            return SessionsOf(device);
        }
        catch (Exception ex)
        {
            return "(读取失败:" + DescribeComError(ex) + ")";
        }
        finally
        {
            try { device.Dispose(); } catch { }
        }
    }

    /// <summary>某个端点上的音频会话清单，例如"会话数=2 归属=系统声音/Active, WeChatAppEx(4321)/Active"。</summary>
    public static string SessionsOf(MMDevice device)
    {
        int self = 0;
        try { self = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }

        try
        {
            var manager = device.AudioSessionManager;
            if (manager == null) return "(系统未提供会话管理器)";

            manager.RefreshSessions();
            var sessions = manager.Sessions;
            int count = sessions?.Count ?? 0;
            if (count == 0) return "会话数=0";

            var owners = new List<string>();
            for (int i = 0; i < count && i < 24; i++)
            {
                try
                {
                    var session = sessions![i];
                    if (session == null) continue;

                    uint pid = 0;
                    try { pid = session.GetProcessID; } catch { }

                    string who;
                    if (session.IsSystemSoundsSession) who = "系统声音";
                    else if (pid == 0) who = "未知";
                    else if ((int)pid == self) who = "本程序(" + self + ")";
                    else who = ProcessName((int)pid) + "(" + pid + ")";

                    owners.Add(who + "/" + session.State);
                }
                catch (Exception ex)
                {
                    owners.Add("(第" + i + "路读不出:" + DescribeComError(ex) + ")");
                }
            }

            return $"会话数={count} 归属={string.Join(", ", owners)}";
        }
        catch (Exception ex)
        {
            return "(会话清单读取失败:" + DescribeComError(ex) + ")";
        }
    }

    /// <summary>进程名。被保护的进程读不到名字时退回"进程N"，绝不能因为诊断而抛出去。</summary>
    private static string ProcessName(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return string.IsNullOrWhiteSpace(process.ProcessName) ? "进程" + pid : process.ProcessName;
        }
        catch
        {
            return "进程" + pid;
        }
    }

    /// <summary>
    /// 默认录制端点是不是一个"死指针"。是的话返回能直接念给用户听的说明，否则返回空串。
    /// </summary>
    public static string DescribeCaptureDefaultProblem()
    {
        MMDevice? device = OpenDefault(DataFlow.Capture, Role.Console, out string? openError);
        if (device == null)
            return string.IsNullOrEmpty(openError) ? "" : $"取默认录制设备失败: {openError}";

        try
        {
            string id = device.ID;
            string name = SafeName(device);
            string verdict = ClassifyEndpoint(id);
            if (verdict.StartsWith("可用")) return "";
            return $"系统默认录制设备「{name}」当前{verdict}";
        }
        finally
        {
            device.Dispose();
        }
    }

    /// <summary>
    /// 只读一次混音格式作为激活探针：能读到说明端点真的可用。
    /// 不 Initialize、不占通道，所以不会影响通话里其它应用的音频图。
    /// </summary>
    public static bool Activatable(MMDevice? device)
    {
        if (device == null) return false;
        try
        {
            return device.AudioClient.MixFormat != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 共享模式下该端点是否自报支持指定格式。
    /// 实测注意：返回 False 并不代表套上去会失败——往 44100Hz/单声道端点硬塞 48k/16bit/立体声，
    /// StartRecording 照样成功，1.2 秒照样收到 222584 字节。这道关的意义是"只用在端点自己承认的格式"，
    /// 免得内容与真实格式错位，不是防崩。
    /// </summary>
    public static bool SupportsFormat(MMDevice? device, WaveFormat format)
    {
        if (device == null || format == null) return false;
        try
        {
            return device.AudioClient.IsFormatSupported(AudioClientShareMode.Shared, format);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把异常压成一行适合进日志的文本。COMException 的 Message 末尾本来就带 "(0x…)"，
    /// 再拼一次会变成 "… (0x80070490) (0x80070490)"——这些字符串是用户直接贴给我们的，
    /// 重复一次就会让人怀疑是不是两个不同的错。
    /// </summary>
    public static string DescribeComError(Exception ex)
    {
        if (ex is System.Runtime.InteropServices.COMException com)
        {
            string code = $"0x{com.HResult:X8}";
            return com.Message.Contains(code, StringComparison.OrdinalIgnoreCase)
                ? com.Message
                : $"{com.Message} ({code})";
        }

        return $"{ex.GetType().Name}: {ex.Message}";
    }

    private static string SafeName(MMDevice device)
    {
        try
        {
            return device.FriendlyName;
        }
        catch
        {
            return "(名称读取失败)";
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

    public static string ReadInstancePath(MMDevice device)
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
    /// 当前可用的录制端点清单（供设置界面选择"优先录音设备"）。
    /// 只返回 Active 且能读出混音格式的端点：列表里出现一台点开就失败的设备只会让用户更困惑。
    /// 每次调用都重新枚举，不缓存——蓝牙端点回切后 ID 和名字都会变。
    /// </summary>
    public static List<AudioEndpointInfo> ActiveCaptureEndpoints()
    {
        var list = new List<AudioEndpointInfo>();
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            for (int i = 0; collection != null && i < collection.Count; i++)
            {
                MMDevice? device = null;
                try
                {
                    device = collection[i];
                    if (device == null || !Activatable(device)) continue;

                    var info = Describe(device);
                    if (info.FormatUnavailable || info.Id.Length == 0) continue;
                    list.Add(info);
                }
                catch
                {
                    // 单个端点读不出来不影响其他设备
                }
                finally
                {
                    device?.Dispose();
                }
            }
        }
        catch
        {
            // 枚举失败返回已经取到的部分
        }
        finally
        {
            enumerator?.Dispose();
        }

        return list;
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
