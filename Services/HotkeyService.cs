using System.Windows.Forms;
using CallRecording.Models;
using MySharedProject.Model;

namespace CallRecording.Services;

/// <summary>
/// 全局快捷键服务：负责读取/保存配置，并把“开始/结束录音”两个快捷键注册到 <see cref="GlobalHotkey"/>。
/// 注册失败时保持旧快捷键继续生效，界面显示与配置文件也回退到旧值，避免三边不一致。
/// </summary>
public class HotkeyService : IDisposable
{
    private static readonly HotkeyDefinition DefaultStart = new(Keys.F9);
    private static readonly HotkeyDefinition DefaultStop = new(Keys.End, ctrl: true);

    private readonly Logms _logms;
    private readonly AppState _appState;
    private readonly GlobalHotkey _globalHotkey;
    private HotkeyDefinition _currentHotkey = DefaultStart;
    private HotkeyDefinition _currentStopHotkey = DefaultStop;
    private int _startHotkeyId;
    private int _stopHotkeyId;
    private bool _disposed;

    public event Action? OnHotkeyPressed;
    public event Action? OnStopHotkeyPressed;

    public HotkeyService(Logms logms, AppState appState)
    {
        _logms = logms;
        _appState = appState;
        _globalHotkey = new GlobalHotkey();
        LoadSettings();
        RegisterAll();
    }

    private void LoadSettings()
    {
        _currentHotkey = HotkeyDefinition.TryParse(ConfigurationHelper.GetSetting("录音快捷键")) ?? DefaultStart;
        _currentStopHotkey = HotkeyDefinition.TryParse(ConfigurationHelper.GetSetting("结束录音快捷键")) ?? DefaultStop;
    }

    private void RegisterAll()
    {
        if (!TryRegisterStart(_currentHotkey, out string startError))
        {
            _logms.LogWarning($"录音快捷键 {_currentHotkey} 注册失败（{startError}），本次运行将无法用快捷键启动录音", "设置");
        }

        if (!TryRegisterStop(_currentStopHotkey, out string stopError))
        {
            _logms.LogWarning($"结束录音快捷键 {_currentStopHotkey} 注册失败（{stopError}），本次运行将无法用快捷键结束录音", "设置");
        }
    }

    private bool TryRegisterStart(HotkeyDefinition definition, out string error)
    {
        return _globalHotkey.Register(definition, () => OnHotkeyPressed?.Invoke(), out _startHotkeyId, out error);
    }

    private bool TryRegisterStop(HotkeyDefinition definition, out string error)
    {
        return _globalHotkey.Register(definition, HandleStopHotkey, out _stopHotkeyId, out error);
    }

    /// <summary>
    /// 默认结束快捷键只在录音中才上报：Ctrl+End 在编辑器/浏览器里也是常用组合，
    /// 不属于录音状态时不应该被助手拦截成停止录音。
    /// </summary>
    private void HandleStopHotkey()
    {
        if (!_appState.IsRecording) return;
        OnStopHotkeyPressed?.Invoke();
    }

    public HotkeyDefinition CurrentHotkey => _currentHotkey;

    public HotkeyDefinition CurrentStopHotkey => _currentStopHotkey;

    /// <summary>设置开始快捷键；注册失败时自动恢复旧值并返回 false</summary>
    public bool SetHotkey(HotkeyDefinition hotkey)
    {
        if (hotkey == null || !hotkey.IsValid)
        {
            _logms.LogWarning("录音快捷键无效，未做修改", "设置");
            return false;
        }

        _globalHotkey.Unregister(_startHotkeyId);
        _startHotkeyId = 0;

        if (TryRegisterStart(hotkey, out string error))
        {
            _currentHotkey = hotkey;
            ConfigurationHelper.SetSetting("录音快捷键", hotkey.ToString());
            _logms.LogMessage($"录音快捷键已设置为: {hotkey}", "设置");
            return true;
        }

        // 注册失败：把旧快捷键重新注册回去，保证本次运行仍然可用
        TryRegisterStart(_currentHotkey, out _);
        ConfigurationHelper.SetSetting("录音快捷键", _currentHotkey.ToString());
        _logms.LogMessage($"快捷键 {hotkey} 注册失败（{error}），已恢复为: {_currentHotkey}", "设置");
        return false;
    }

    /// <summary>设置结束快捷键；注册失败时自动恢复旧值并返回 false</summary>
    public bool SetStopHotkey(HotkeyDefinition hotkey)
    {
        if (hotkey == null || !hotkey.IsValid)
        {
            _logms.LogWarning("结束录音快捷键无效，未做修改", "设置");
            return false;
        }

        _globalHotkey.Unregister(_stopHotkeyId);
        _stopHotkeyId = 0;

        if (TryRegisterStop(hotkey, out string error))
        {
            _currentStopHotkey = hotkey;
            ConfigurationHelper.SetSetting("结束录音快捷键", hotkey.ToString());
            _logms.LogMessage($"结束录音快捷键已设置为: {hotkey}", "设置");
            return true;
        }

        TryRegisterStop(_currentStopHotkey, out _);
        ConfigurationHelper.SetSetting("结束录音快捷键", _currentStopHotkey.ToString());
        _logms.LogMessage($"快捷键 {hotkey} 注册失败（{error}），已恢复为: {_currentStopHotkey}", "设置");
        return false;
    }

    public void UnregisterAll()
    {
        _globalHotkey.Unregister(_startHotkeyId);
        _globalHotkey.Unregister(_stopHotkeyId);
        _startHotkeyId = 0;
        _stopHotkeyId = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;

        UnregisterAll();
        // 退订事件，避免下次创建 HotkeyService 时旧订阅还挂在同一个服务上
        OnHotkeyPressed = null;
        OnStopHotkeyPressed = null;
        _globalHotkey.Dispose();
        _disposed = true;

        GC.SuppressFinalize(this);
    }
}
