using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Interop;
using CallRecording.Interop;

namespace CallRecording.Models;

/// <summary>
/// 一个全局快捷键定义：主键 + 修饰键。
/// 配置里保存为 "Ctrl + End" 这种可读文本，解析时同时兼容 "Ctrl+End" 和旧版只存主键的写法。
/// </summary>
public sealed class HotkeyDefinition : IEquatable<HotkeyDefinition>
{
    public Keys Key { get; }
    public bool Ctrl { get; }
    public bool Alt { get; }
    public bool Shift { get; }
    public bool Win { get; }

    public HotkeyDefinition(Keys key, bool ctrl = false, bool alt = false, bool shift = false, bool win = false)
    {
        Key = key;
        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
        Win = win;
    }

    /// <summary>主键必须是真实按键，不能是单独的修饰键</summary>
    public bool IsValid => Key != Keys.None && !IsModifierKey(Key);

    private static bool IsModifierKey(Keys key)
    {
        return key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
            or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
            or Keys.Menu or Keys.LMenu or Keys.RMenu
            or Keys.LWin or Keys.RWin;
    }

    /// <summary>
    /// 解析配置文本。无法解析时返回 null，由调用方决定回落到哪个默认值。
    /// 支持 "F9"、"Ctrl+End"、"Alt + Shift + A" 等写法。
    /// </summary>
    public static HotkeyDefinition? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "NULL") return null;

        bool ctrl = false, alt = false, shift = false, win = false;
        Keys key = Keys.None;

        foreach (string part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    ctrl = true;
                    continue;
                case "alt":
                    alt = true;
                    continue;
                case "shift":
                    shift = true;
                    continue;
                case "win":
                case "windows":
                    win = true;
                    continue;
            }

            if (!Enum.TryParse(part, true, out Keys parsed)) return null;
            key = parsed;
        }

        var definition = new HotkeyDefinition(key, ctrl, alt, shift, win);
        return definition.IsValid ? definition : null;
    }

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(Key.ToString());
        return string.Join(" + ", parts);
    }

    public bool Equals(HotkeyDefinition? other)
    {
        return other != null
               && Key == other.Key
               && Ctrl == other.Ctrl
               && Alt == other.Alt
               && Shift == other.Shift
               && Win == other.Win;
    }

    public override bool Equals(object? obj) => Equals(obj as HotkeyDefinition);

    public override int GetHashCode() => HashCode.Combine(Key, Ctrl, Alt, Shift, Win);
}

/// <summary>
/// 全局快捷键注册器。
/// 使用 RegisterHotKey + 消息窗口，而不是 WH_KEYBOARD_LL 低层键盘钩子：
/// 低层钩子会看到用户所有按键、命中时还会吞掉按键，既容易被安全软件误判，
/// 也会让其他程序收不到本应正常的按键。RegisterHotKey 由系统转发 WM_HOTKEY，行为更规范。
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    /// <summary>消息窗口的父句柄：HWND_MESSAGE 表示只收消息、不显示</summary>
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly Dictionary<int, Action> _actions = new();
    private readonly object _sync = new();
    private HwndSource? _source;
    private IntPtr _handle;
    private int _nextId = 0x1000;
    private bool _disposed;

    public GlobalHotkey()
    {
        var parameters = new HwndSourceParameters("CallRecording.HotkeyWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage
        };

        try
        {
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);
            _handle = _source.Handle;
        }
        catch
        {
            // 消息窗口创建失败不能让整个软件起不来：Register 会返回“热键消息窗口创建失败”，
            // 用户仍可正常录音，只是快捷键不可用。
            _source = null;
            _handle = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 注册一个快捷键。成功时返回注册 ID，失败时 error 带回系统错误原因。
    /// 同一个快捷键被重复注册时，系统会返回冲突，由调用方决定如何回退。
    /// </summary>
    public bool Register(HotkeyDefinition definition, Action callback, out int id, out string error)
    {
        id = 0;
        error = string.Empty;

        if (_disposed)
        {
            error = "热键服务已释放";
            return false;
        }

        if (definition == null || !definition.IsValid)
        {
            error = "无效的快捷键";
            return false;
        }

        if (_handle == IntPtr.Zero)
        {
            error = "热键消息窗口创建失败";
            return false;
        }

        int newId = Interlocked.Increment(ref _nextId);
        uint modifiers = 0;
        if (definition.Ctrl) modifiers |= MOD_CONTROL;
        if (definition.Alt) modifiers |= MOD_ALT;
        if (definition.Shift) modifiers |= MOD_SHIFT;
        if (definition.Win) modifiers |= MOD_WIN;
        modifiers |= MOD_NOREPEAT;

        if (!NativeMethods.RegisterHotKey(_handle, newId, modifiers, (uint)definition.Key))
        {
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        lock (_sync)
        {
            _actions[newId] = callback;
        }

        id = newId;
        return true;
    }

    /// <summary>注销一个已注册的快捷键；id 为 0 时安全地什么都不做</summary>
    public void Unregister(int id)
    {
        if (id == 0) return;

        lock (_sync)
        {
            _actions.Remove(id);
        }

        if (_handle != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_handle, id);
        }
    }

    public void UnregisterAll()
    {
        int[] ids;
        lock (_sync)
        {
            ids = _actions.Keys.ToArray();
        }

        foreach (int id in ids) Unregister(id);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_HOTKEY) return IntPtr.Zero;

        int id = wParam.ToInt32();
        Action? callback = null;
        lock (_sync)
        {
            if (_actions.TryGetValue(id, out Action? action)) callback = action;
        }

        if (callback == null) return IntPtr.Zero;

        handled = true;
        try
        {
            callback();
        }
        catch
        {
            // 热键回调异常绝不能冒泡到窗口消息循环，否则会带走整个进程
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        UnregisterAll();

        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }

        _handle = IntPtr.Zero;
    }

}
