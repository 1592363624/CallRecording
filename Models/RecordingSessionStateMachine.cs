namespace CallRecording.Models;

/// <summary>一次录音会话的显式状态。原来这些状态散落在多个 volatile 布尔字段里，只能靠注释理解。</summary>
public enum RecordingSessionState
{
    Idle,
    Beginning,
    Recording,
    Paused,
    Stopping,
    Finalizing
}

/// <summary>
/// 录音会话状态机。只负责“允许哪些状态转换”，不碰设备/文件/线程。
/// 放在 Recorder 外面是为了能单元测试：连打两通、挂断落在启动中、收尾异常这些场景，
/// 先把状态转换固定下来，再逐步搬迁设备逻辑。
/// </summary>
public sealed class RecordingSessionStateMachine
{
    private static readonly Dictionary<RecordingSessionState, RecordingSessionState[]> Allowed = new()
    {
        [RecordingSessionState.Idle] = new[] { RecordingSessionState.Beginning },
        [RecordingSessionState.Beginning] = new[]
        {
            RecordingSessionState.Recording,
            RecordingSessionState.Stopping,
            RecordingSessionState.Idle
        },
        [RecordingSessionState.Recording] = new[]
        {
            RecordingSessionState.Paused,
            RecordingSessionState.Stopping,
            RecordingSessionState.Idle
        },
        [RecordingSessionState.Paused] = new[]
        {
            RecordingSessionState.Recording,
            RecordingSessionState.Stopping,
            RecordingSessionState.Idle,
            // 暂停中挂断后立刻重拨：上一通还没走完收尾，新会话可以在同一状态机里重新进入 Beginning
            RecordingSessionState.Beginning
        },
        [RecordingSessionState.Stopping] = new[]
        {
            RecordingSessionState.Finalizing,
            RecordingSessionState.Idle,
            // 上一通已请求停止、收尾还没落地时，新一通可以开始建立
            RecordingSessionState.Beginning
        },
        [RecordingSessionState.Finalizing] = new[]
        {
            RecordingSessionState.Idle,
            // 上一通正在后台混音时，新一通已经开始建立
            RecordingSessionState.Beginning
        }
    };

    private int _state = (int)RecordingSessionState.Idle;

    public RecordingSessionState State => (RecordingSessionState)Volatile.Read(ref _state);

    /// <summary>
    /// 尝试转换。非法转换返回 false 且不改状态；调用方记录警告即可，
    /// 不要因为状态机拒绝而中断录音（现场优先保证录音可用）。
    /// </summary>
    public bool TryTransition(RecordingSessionState next)
    {
        RecordingSessionState current = State;
        if (current == next) return true;

        if (!Allowed.TryGetValue(current, out RecordingSessionState[]? targets)
            || !targets.Contains(next))
        {
            return false;
        }

        Volatile.Write(ref _state, (int)next);
        return true;
    }

    /// <summary>强制回到 Idle：仅用于启动失败/收尾完成的兜底</summary>
    public void Reset()
    {
        Volatile.Write(ref _state, (int)RecordingSessionState.Idle);
    }
}
