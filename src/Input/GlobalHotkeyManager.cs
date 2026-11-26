using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Tajva.Input;

public enum HotkeyAction
{
    Record = 1,
    ModeToggle = 2,
    ReplayContinuation = 3
}

[Flags]
public enum KeyModifiers
{
    None = 0,
    LCtrl = 1 << 0,
    RCtrl = 1 << 1,
    AnyCtrl = 1 << 2,
    LShift = 1 << 3,
    RShift = 1 << 4,
    AnyShift = 1 << 5,
    LAlt = 1 << 6,
    RAlt = 1 << 7,
    AnyAlt = 1 << 8,
    LWin = 1 << 9,
    RWin = 1 << 10,
    AnyWin = 1 << 11
}

public sealed record HotkeyBinding(HotkeyAction Action, string RawSpec, KeyModifiers Modifiers, uint TriggerVk);

/// <summary>
/// Win32 低レベルキーボードフック (WH_KEYBOARD_LL) を使った完全ヘッドレスなホットキーマネージャ。
/// - Push-to-Talk 向けの KeyDown / KeyUp 両検知（オートリピート抑止付き）
/// - 左Ctrl (LCtrl) / 左Shift (LShift) / 左Alt (LAlt) 等の左右修飾キーの厳密な区別
/// - トリガーキーの他アプリへの漏れ抑止（CapsLock切替やブラウザ/ゲーム側への誤爆防止）
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint WM_QUIT = 0x0012;

    private const uint VK_LSHIFT = 0xA0;
    private const uint VK_RSHIFT = 0xA1;
    private const uint VK_LCONTROL = 0xA2;
    private const uint VK_RCONTROL = 0xA3;
    private const uint VK_LMENU = 0xA4;
    private const uint VK_RMENU = 0xA5;
    private const uint VK_LWIN = 0x5B;
    private const uint VK_RWIN = 0x5C;

    private readonly bool _suppressTriggerKey;
    private readonly List<HotkeyBinding> _bindings = new();
    private readonly HashSet<uint> _pressedVks = new();
    private readonly Dictionary<uint, HotkeyAction> _activeActionsByTriggerVk = new();
    private readonly HashSet<uint> _suppressedTriggerVks = new();
    private readonly ManualResetEventSlim _startedEvent = new(false);

    private LowLevelKeyboardProc? _hookProcDelegate;
    private IntPtr _hookHandle = IntPtr.Zero;
    private Thread? _thread;
    private uint _nativeThreadId;
    private bool _disposed;

    public bool IsHookActive { get; private set; }
    public int RegisteredCount => IsHookActive ? _bindings.Count : 0;

    public event Action<HotkeyAction>? HotkeyDown;
    public event Action<HotkeyAction>? HotkeyUp;

    public GlobalHotkeyManager(bool suppressTriggerKey = true)
    {
        _suppressTriggerKey = suppressTriggerKey;
    }

    public void RegisterBinding(HotkeyAction action, string hotkeySpec)
    {
        if (string.IsNullOrWhiteSpace(hotkeySpec)) return;
        var (mods, vk) = ParseHotkey(hotkeySpec);
        _bindings.Add(new HotkeyBinding(action, hotkeySpec.Trim(), mods, vk));
    }

    public void Start()
    {
        if (_thread is not null) return;

        _thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "Win32-LowLevelKeyboardHook"
        };
        _thread.Start();
        _startedEvent.Wait(TimeSpan.FromSeconds(5));
    }

    private void MessageLoop()
    {
        _nativeThreadId = GetCurrentThreadId();
        _hookProcDelegate = HookCallback;

        try
        {
            using var currentProcess = Process.GetCurrentProcess();
            using var currentModule = currentProcess.MainModule;
            IntPtr hMod = currentModule is not null ? GetModuleHandle(currentModule.ModuleName) : IntPtr.Zero;

            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProcDelegate, hMod, 0);
            if (_hookHandle != IntPtr.Zero)
            {
                IsHookActive = true;
                foreach (var b in _bindings)
                {
                    Console.WriteLine($"[Hotkey] 監視開始 (WH_KEYBOARD_LL): {b.Action} = {b.RawSpec}");
                }
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                Console.WriteLine($"[Hotkey] キーボードフック登録失敗 (Win32Error={err})");
            }
        }
        finally
        {
            _startedEvent.Set();
        }

        if (!IsHookActive) return;

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
            IsHookActive = false;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;

            if (isDown || isUp)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                uint vk = info.vkCode;

                if (isDown)
                {
                    bool wasAlreadyDown = !_pressedVks.Add(vk);

                    // すでに発動中のトリガーキーのリピートはそのまま抑止して再発火を防ぐ
                    if (wasAlreadyDown && _activeActionsByTriggerVk.ContainsKey(vk))
                    {
                        return _suppressTriggerKey && _suppressedTriggerVks.Contains(vk)
                            ? (IntPtr)1
                            : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                    }

                    // 非修飾キー（または単独バインド）に対して一致するホットキーを検索
                    if (!wasAlreadyDown && TryMatchBinding(vk, out var matched))
                    {
                        _activeActionsByTriggerVk[vk] = matched.Action;

                        // 修飾キー自身は絶対に抑止しない（他操作を壊さないため）
                        bool shouldSuppress = _suppressTriggerKey && !IsModifierVk(vk);
                        if (shouldSuppress)
                        {
                            _suppressedTriggerVks.Add(vk);
                        }

                        var action = matched.Action;
                        Task.Run(() => HotkeyDown?.Invoke(action));

                        if (shouldSuppress)
                        {
                            return (IntPtr)1;
                        }
                    }
                }
                else // isUp
                {
                    _pressedVks.Remove(vk);

                    if (_activeActionsByTriggerVk.Remove(vk, out var endedAction))
                    {
                        bool wasSuppressed = _suppressedTriggerVks.Remove(vk);
                        Task.Run(() => HotkeyUp?.Invoke(endedAction));

                        if (wasSuppressed)
                        {
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool TryMatchBinding(uint triggerVk, out HotkeyBinding matched)
    {
        foreach (var b in _bindings)
        {
            if (b.TriggerVk != triggerVk) continue;
            if (ModifiersMatch(b.Modifiers))
            {
                matched = b;
                return true;
            }
        }

        matched = default!;
        return false;
    }

    private bool ModifiersMatch(KeyModifiers required)
    {
        bool lCtrl = IsKeyDown(VK_LCONTROL);
        bool rCtrl = IsKeyDown(VK_RCONTROL);
        bool lShift = IsKeyDown(VK_LSHIFT);
        bool rShift = IsKeyDown(VK_RSHIFT);
        bool lAlt = IsKeyDown(VK_LMENU);
        bool rAlt = IsKeyDown(VK_RMENU);
        bool lWin = IsKeyDown(VK_LWIN);
        bool rWin = IsKeyDown(VK_RWIN);

        if (!CheckModifierPair(lCtrl, rCtrl, required.HasFlag(KeyModifiers.LCtrl), required.HasFlag(KeyModifiers.RCtrl), required.HasFlag(KeyModifiers.AnyCtrl)))
            return false;
        if (!CheckModifierPair(lShift, rShift, required.HasFlag(KeyModifiers.LShift), required.HasFlag(KeyModifiers.RShift), required.HasFlag(KeyModifiers.AnyShift)))
            return false;
        if (!CheckModifierPair(lAlt, rAlt, required.HasFlag(KeyModifiers.LAlt), required.HasFlag(KeyModifiers.RAlt), required.HasFlag(KeyModifiers.AnyAlt)))
            return false;
        if (!CheckModifierPair(lWin, rWin, required.HasFlag(KeyModifiers.LWin), required.HasFlag(KeyModifiers.RWin), required.HasFlag(KeyModifiers.AnyWin)))
            return false;

        return true;
    }

    private static bool CheckModifierPair(bool leftDown, bool rightDown, bool reqLeft, bool reqRight, bool reqAny)
    {
        if (reqAny) return leftDown || rightDown;
        if (reqLeft && reqRight) return leftDown && rightDown;
        if (reqLeft) return leftDown && !rightDown;
        if (reqRight) return rightDown && !leftDown;
        return !leftDown && !rightDown;
    }

    private bool IsKeyDown(uint vk) => _pressedVks.Contains(vk) || (GetAsyncKeyState((int)vk) & 0x8000) != 0;

    private static bool IsModifierVk(uint vk) =>
        vk is VK_LSHIFT or VK_RSHIFT or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU or VK_LWIN or VK_RWIN;

    public static (KeyModifiers Modifiers, uint TriggerVk) ParseHotkey(string spec)
    {
        var modifiers = KeyModifiers.None;
        uint vk = 0;

        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "LCTRL":
                case "LCONTROL":
                case "LEFTCTRL":
                    modifiers |= KeyModifiers.LCtrl;
                    break;
                case "RCTRL":
                case "RCONTROL":
                case "RIGHTCTRL":
                    modifiers |= KeyModifiers.RCtrl;
                    break;
                case "CTRL":
                case "CONTROL":
                    modifiers |= KeyModifiers.AnyCtrl;
                    break;

                case "LSHIFT":
                case "LEFTSHIFT":
                    modifiers |= KeyModifiers.LShift;
                    break;
                case "RSHIFT":
                case "RIGHTSHIFT":
                    modifiers |= KeyModifiers.RShift;
                    break;
                case "SHIFT":
                    modifiers |= KeyModifiers.AnyShift;
                    break;

                case "LALT":
                case "LEFTALT":
                    modifiers |= KeyModifiers.LAlt;
                    break;
                case "RALT":
                case "RIGHTALT":
                    modifiers |= KeyModifiers.RAlt;
                    break;
                case "ALT":
                    modifiers |= KeyModifiers.AnyAlt;
                    break;

                case "LWIN":
                case "LEFTWIN":
                    modifiers |= KeyModifiers.LWin;
                    break;
                case "RWIN":
                case "RIGHTWIN":
                    modifiers |= KeyModifiers.RWin;
                    break;
                case "WIN":
                case "WINDOWS":
                case "META":
                    modifiers |= KeyModifiers.AnyWin;
                    break;

                default:
                    vk = ParseVirtualKey(part);
                    break;
            }
        }

        if (vk == 0)
        {
            throw new ArgumentException($"ホットキー指定が不正です（トリガーキーが必要です）: '{spec}'");
        }

        return (modifiers, vk);
    }

    private static uint ParseVirtualKey(string key)
    {
        string upper = key.ToUpperInvariant();

        if (upper.Length == 1)
        {
            char c = upper[0];
            if (c is >= 'A' and <= 'Z') return c;
            if (c is >= '0' and <= '9') return c;
        }

        if (upper.StartsWith('F') && int.TryParse(upper[1..], out int fNum) && fNum is >= 1 and <= 24)
        {
            return (uint)(0x70 + (fNum - 1));
        }

        return upper switch
        {
            "SPACE" => 0x20,
            "ENTER" or "RETURN" => 0x0D,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1B,
            "BACKSPACE" or "BACK" => 0x08,
            "CAPSLOCK" or "CAPS" => 0x14,
            "NONCONVERT" or "MUHENKAN" or "無変換" => 0x1D,
            "CONVERT" or "HENKAN" or "変換" => 0x1C,
            "KANA" or "HIRAGANA" or "カナ" => 0xF2,
            "BACKQUOTE" or "GRAVE" or "OEM3" or "`" => 0xC0,
            "OEM1" or ":" => 0xBA,
            "OEMPLUS" or ";" => 0xBB,
            "OEMCOMMA" or "," => 0xBC,
            "OEMMINUS" or "-" => 0xBD,
            "OEMPERIOD" or "." => 0xBE,
            "OEM2" or "/" => 0xBF,
            "OEM4" or "[" => 0xDB,
            "OEM5" or "\\" => 0xDC,
            "OEM6" or "]" => 0xDD,
            "OEM7" or "^" => 0xDE,
            "INSERT" or "INS" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "PAUSE" => 0x13,
            "SCROLLLOCK" => 0x91,
            "NUMPAD0" => 0x60,
            "NUMPAD1" => 0x61,
            "NUMPAD2" => 0x62,
            "NUMPAD3" => 0x63,
            "NUMPAD4" => 0x64,
            "NUMPAD5" => 0x65,
            "NUMPAD6" => 0x66,
            "NUMPAD7" => 0x67,
            "NUMPAD8" => 0x68,
            "NUMPAD9" => 0x69,
            _ => throw new ArgumentException($"未対応のキー名です: '{key}'")
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_nativeThreadId != 0)
        {
            PostThreadMessage(_nativeThreadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
        }

        _thread?.Join(TimeSpan.FromSeconds(2));
        _startedEvent.Dispose();
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
