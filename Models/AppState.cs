namespace CallRecording.Models;

/// <summary>
/// 进程级应用状态。替代原来的 GlobalsVariables 静态字段：
/// 状态通过组合根注入，谁读谁写、生命周期都由容器管理，测试里也可以替换成独立实例。
/// </summary>
public sealed class AppState
{
    private int _isRecording;
    private int _hasNewVersion;

    /// <summary>当前是否有录音会话在运行（供停止热键等跨模块判断）</summary>
    public bool IsRecording
    {
        get => Volatile.Read(ref _isRecording) != 0;
        set => Volatile.Write(ref _isRecording, value ? 1 : 0);
    }

    /// <summary>是否检测到新版本（在线状态灯会据此变成“有新版本”）</summary>
    public bool HasNewVersion
    {
        get => Volatile.Read(ref _hasNewVersion) != 0;
        set => Volatile.Write(ref _hasNewVersion, value ? 1 : 0);
    }
}
