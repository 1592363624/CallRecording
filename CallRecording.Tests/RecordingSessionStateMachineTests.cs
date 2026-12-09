using CallRecording.Models;
using Xunit;

namespace CallRecording.Tests;

/// <summary>
/// 录音会话状态机测试：把“连打两通/挂断落在启动中/收尾未完成时新会话开始”
/// 这些现场高频路径固化成允许的状态转换，避免以后改 Recorder 时悄悄破坏。
/// </summary>
public class RecordingSessionStateMachineTests
{
    [Fact]
    public void NormalLifecycle_IsAllowed()
    {
        var machine = new RecordingSessionStateMachine();

        Assert.True(machine.TryTransition(RecordingSessionState.Beginning));
        Assert.True(machine.TryTransition(RecordingSessionState.Recording));
        Assert.True(machine.TryTransition(RecordingSessionState.Paused));
        Assert.True(machine.TryTransition(RecordingSessionState.Recording));
        Assert.True(machine.TryTransition(RecordingSessionState.Stopping));
        Assert.True(machine.TryTransition(RecordingSessionState.Finalizing));
        Assert.True(machine.TryTransition(RecordingSessionState.Idle));
        Assert.Equal(RecordingSessionState.Idle, machine.State);
    }

    [Fact]
    public void StopDuringBeginning_IsAllowed()
    {
        var machine = new RecordingSessionStateMachine();
        Assert.True(machine.TryTransition(RecordingSessionState.Beginning));

        Assert.True(machine.TryTransition(RecordingSessionState.Stopping));
        Assert.True(machine.TryTransition(RecordingSessionState.Finalizing));
        Assert.True(machine.TryTransition(RecordingSessionState.Idle));
    }

    [Fact]
    public void NewSessionDuringFinalizing_IsAllowed()
    {
        var machine = new RecordingSessionStateMachine();
        Assert.True(machine.TryTransition(RecordingSessionState.Beginning));
        Assert.True(machine.TryTransition(RecordingSessionState.Recording));
        Assert.True(machine.TryTransition(RecordingSessionState.Stopping));
        Assert.True(machine.TryTransition(RecordingSessionState.Finalizing));

        // 上一通还在后台混音，新一通已经开始建立
        Assert.True(machine.TryTransition(RecordingSessionState.Beginning));
        Assert.Equal(RecordingSessionState.Beginning, machine.State);
    }

    [Fact]
    public void IllegalTransition_IsRejectedWithoutChangingState()
    {
        var machine = new RecordingSessionStateMachine();
        Assert.True(machine.TryTransition(RecordingSessionState.Beginning));

        // Beginning 不能直接进入 Paused
        Assert.False(machine.TryTransition(RecordingSessionState.Paused));
        Assert.Equal(RecordingSessionState.Beginning, machine.State);
    }

    [Fact]
    public void Reset_AlwaysReturnsToIdle()
    {
        var machine = new RecordingSessionStateMachine();
        Assert.True(machine.TryTransition(RecordingSessionState.Beginning));
        Assert.True(machine.TryTransition(RecordingSessionState.Recording));

        machine.Reset();

        Assert.Equal(RecordingSessionState.Idle, machine.State);
    }
}
