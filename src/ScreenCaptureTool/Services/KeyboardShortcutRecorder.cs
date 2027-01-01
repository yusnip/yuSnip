using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Services;

/// <summary>动作键盘快捷键原生录制；辅助键不触发 Tab 导航、空格点击或大小写切换。</summary>
internal sealed class KeyboardShortcutRecorder : IDisposable
{
    private static readonly HashSet<KeyboardShortcutRecorder> Draining = [];
    private readonly MessageOnlyWindow _pump = new();
#if !MACOS
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
#endif
    private RecordingState _state = new([]);
    private readonly nint _window;
    private readonly Action<uint, uint> _completed;
    private readonly Action _rejected;
    private readonly nuint _testInputTag;
    private bool _finished;
    private nint _hook;
    private long _cancelledAt;
    internal int ObservedHookEvents { get; private set; }
#if MACOS
    private Avalonia.Controls.Window? _avWindow;
    private EventHandler<Avalonia.Input.KeyEventArgs>? _keyDown, _keyUp;
    private EventHandler? _deactivatedHandler, _closedHandler;

    /// <summary>
    /// macOS 没有 SetWindowsHookEx / 消息泵：改挂在本窗口的隧道 KeyDown/KeyUp 上录制（调用方已 Focus），
    /// 状态机 <see cref="RecordingState"/> 与 Windows 完全共用。键码按 Win32 VK 口径喂入，其中 ⌘ 记作 Ctrl、⌃ 记作 Win，
    /// 与 HotKeyManager(macOS) 注册时的映射（MOD_CONTROL→Cmd、MOD_WIN→Control）互逆。
    /// </summary>
    internal KeyboardShortcutRecorder(nint window, Action<uint, uint> completed, Action rejected, nuint testInputTag = 0,
        Avalonia.Controls.Window? hostWindow = null)
    {
        _window = window; _completed = completed; _rejected = rejected; _testInputTag = testInputTag;
        var target = hostWindow
            ?? (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                ?.Windows.FirstOrDefault(w => w.TryGetPlatformHandle()?.Handle == window)
            ?? throw new InvalidOperationException("录制窗口尚未就绪");
        _avWindow = target;
        _state = new RecordingState([]);
        _keyDown = (_, e) => ReadMacKey(e, up: false);
        _keyUp = (_, e) => ReadMacKey(e, up: true);
        target.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, _keyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        target.AddHandler(Avalonia.Input.InputElement.KeyUpEvent, _keyUp, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        target.Deactivated += (_deactivatedHandler = (_, _) => { if (_state.Active) Cancel(); });
        target.Closed += (_closedHandler = (_, _) => { if (!_finished) { _state.Cancel(); Finish(); } });
    }

    private readonly HashSet<uint> _syntheticModifiers = [];

    private static bool IsMacModifierKey(Avalonia.Input.Key key)
        => key is Avalonia.Input.Key.LWin or Avalonia.Input.Key.RWin
            or Avalonia.Input.Key.LeftCtrl or Avalonia.Input.Key.RightCtrl
            or Avalonia.Input.Key.LeftAlt or Avalonia.Input.Key.RightAlt
            or Avalonia.Input.Key.LeftShift or Avalonia.Input.Key.RightShift;

    private static IEnumerable<uint> MacModifierVks(Avalonia.Input.KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta)) yield return 0xA2;    // ⌘ → MOD_CONTROL
        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt)) yield return 0xA4;     // ⌥
        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift)) yield return 0xA0;   // ⇧
        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Control)) yield return 0x5B; // ⌃ → MOD_WIN
    }

    private void ReadMacKey(Avalonia.Input.KeyEventArgs e, bool up)
    {
        if (_finished) return;
        ObservedHookEvents++;
        var key = e.Key == Avalonia.Input.Key.Return ? Avalonia.Input.Key.Enter : e.Key;
        uint vk = MacKeyToVirtualKey(key, e.KeyModifiers, up);
        if (vk == 0) return;
        if (IsMacModifierKey(key))
        {
            var modifierResult = _state.Read(vk, up);
            if (modifierResult.Consumed) e.Handled = true;
            ApplyResult(modifierResult);
            return;
        }
        if (!up)
        {
            // macOS 的修饰键单独按下时不一定合成 KeyDown；用主键事件的 KeyModifiers 补齐持有修饰键。
            foreach (uint modifierVk in MacModifierVks(e.KeyModifiers))
            {
                if (_state.Owns(modifierVk)) continue;
                var injected = _state.Read(modifierVk, false);
                if (injected.Consumed) _syntheticModifiers.Add(modifierVk);
            }
            var result = _state.Read(vk, false);
            if (result.Consumed) e.Handled = true;
            ApplyResult(result);
            return;
        }
        var keyUpResult = _state.Read(vk, true);
        if (keyUpResult.Consumed) e.Handled = true;
        ApplyResult(keyUpResult);
        if (!_finished)
        {
            foreach (uint modifierVk in _syntheticModifiers.ToArray())
            {
                ApplyResult(_state.Read(modifierVk, true));
                if (_finished) break;
            }
        }
        _syntheticModifiers.Clear();
    }

    // 按下时定下的修饰键 VK，松开时原样取用（松开事件的修饰位可能已不含该键，不能靠它反推）。
    private readonly Dictionary<Avalonia.Input.Key, uint> _modifierVk = [];

    /// <summary>
    /// Avalonia Key → Win32 虚拟键码。Avalonia(macOS) 把 ⌘ 的修饰位报成 Meta、⌃ 报成 Control，
    /// 据此把 ⌘ 记作 VK_LCONTROL/RCONTROL、⌃ 记作 VK_LWIN/RWIN（与注册映射互逆）；不带修饰位时分不清，按 Key 名兜底。
    /// 主键必须经 <see cref="BuiltinShortcutsStore.VirtualKeyOf"/> 转成 Win32 VK，
    /// Avalonia 的 Key 枚举数值与 Win32 VK 并不一致（如 Key.A 不是 0x41）。
    /// </summary>
    private uint MacKeyToVirtualKey(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers modifiers, bool up)
    {
        switch (key)
        {
            case Avalonia.Input.Key.LWin: case Avalonia.Input.Key.RWin:
            case Avalonia.Input.Key.LeftCtrl: case Avalonia.Input.Key.RightCtrl:
            {
                if (up && _modifierVk.Remove(key, out uint heldVk)) return heldVk;
                bool meta = modifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta);
                bool ctrl = modifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
                bool command = meta && !ctrl ? true : ctrl && !meta ? false : key is Avalonia.Input.Key.LWin or Avalonia.Input.Key.RWin;
                uint vk = key is Avalonia.Input.Key.RWin or Avalonia.Input.Key.RightCtrl
                    ? (command ? 0xA3u : 0x5Cu) : (command ? 0xA2u : 0x5Bu);
                if (!up) _modifierVk[key] = vk;
                else _modifierVk.Remove(key);
                return vk;
            }
            case Avalonia.Input.Key.LeftAlt: return 0xA4;
            case Avalonia.Input.Key.RightAlt: return 0xA5;
            case Avalonia.Input.Key.LeftShift: return 0xA0;
            case Avalonia.Input.Key.RightShift: return 0xA1;
            default:
            {
                uint vk = BuiltinShortcutsStore.VirtualKeyOf(key);
                if (vk != 0) return vk;
                if (key >= Avalonia.Input.Key.NumPad0 && key <= Avalonia.Input.Key.NumPad9)
                    return (uint)(0x60 + key - Avalonia.Input.Key.NumPad0);
                if (key >= Avalonia.Input.Key.Multiply && key <= Avalonia.Input.Key.Divide)
                    return (uint)(0x6A + key - Avalonia.Input.Key.Multiply);
                return key switch
                {
                    Avalonia.Input.Key.CapsLock => 0x14,
                    Avalonia.Input.Key.Pause => 0x13,
                    Avalonia.Input.Key.Snapshot => 0x2C,
                    Avalonia.Input.Key.Print => 0x2A,
                    _ => 0,
                };
            }
        }
    }
#else
    internal KeyboardShortcutRecorder(nint window, Action<uint, uint> completed, Action rejected, nuint testInputTag = 0,
        Avalonia.Controls.Window? hostWindow = null)
    {
        _window = window; _completed = completed; _rejected = rejected; _testInputTag = testInputTag; _proc = Callback;
        _pump.MessageReceived += message =>
        {
            if (message.Message != 0x113) return;
            if (_state.Active && NativeMethods.GetForegroundWindow() != _window) Cancel();
            if (!_state.Active && _state.OwnedCount != 0 && Stopwatch.GetElapsedTime(_cancelledAt).TotalSeconds > 3) Finish();
        };
        try
        {
            _pump.InvokeOnPumpThread(() =>
            {
                var held = new List<uint>();
                for (uint vk = 8; vk < 255; vk++)
                    if ((NativeMethods.GetAsyncKeyState((int)vk) & 0x8000) != 0) held.Add(vk);
                _state = new RecordingState(held);
                _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, NativeMethods.GetModuleHandle(null), 0);
                if (_hook == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                if (MousePrefixNative.SetTimer(_pump.Handle, 84, 100, 0) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return true;
            });
        }
        catch { if (_hook != 0) NativeMethods.UnhookWindowsHookEx(_hook); _pump.Dispose(); throw; }
    }
#endif

#if !MACOS
    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code < 0) return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
        ObservedHookEvents++;
        var data = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        if (_testInputTag != 0 && (nuint)data.dwExtraInfo != _testInputTag
            || (data.flags & 0x10) != 0 && (_testInputTag == 0 || (nuint)data.dwExtraInfo != _testInputTag))
            return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
        bool up = (int)wParam is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;
        if (_state.Active && NativeMethods.GetForegroundWindow() != _window) Cancel();
        var result = _state.Read(data.vkCode, up);
        ApplyResult(result);
        return result.Consumed ? 1 : NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }
#endif

    private void ApplyResult(RecordingState.Result result)
    {
        if (result.Cancelled) KeepForDrain();
        if (result.Complete) Finish();
        else if (result.Rejected) _rejected();
    }

    /// <summary>录制状态不访问系统，可在后台验证完整按下／松开流程。</summary>
    internal sealed class RecordingState
    {
        private readonly HashSet<uint> _owned = [], _initiallyHeld;
        private uint _nativeCandidate, _candidateModifiers;
        private bool _invalid;
        internal bool Active { get; private set; } = true;
        internal uint Modifiers { get; private set; }
        internal uint Key { get; private set; }
        internal int OwnedCount => _owned.Count;

        internal RecordingState(IEnumerable<uint> initiallyHeld)
        {
            _initiallyHeld = new(initiallyHeld);
            // GetAsyncKeyState 同时报通用键和左右键；钩子只报左右键，不能留下永远等不到松开的别名。
            _initiallyHeld.Remove(0x10); _initiallyHeld.Remove(0x11); _initiallyHeld.Remove(0x12);
        }

        internal readonly record struct Result(bool Consumed, bool Complete = false, bool Rejected = false, bool Cancelled = false);

        internal Result Read(uint key, bool up)
        {
            if (_initiallyHeld.Contains(key))
            { if (up) _initiallyHeld.Remove(key); return default; }
            if (_owned.Contains(key))
            {
                if (up)
                {
                    // 原有 Ctrl+Space／Ctrl+Tab 等仍可直接录制，未按其他主键时保存旧组合。
                    if (Active && Key == 0 && !_invalid && _nativeCandidate == key)
                    { Key = _nativeCandidate; Modifiers = _candidateModifiers; }
                    _owned.Remove(key);
                    if (_owned.Count == 0)
                    {
                        if (!Active || Key != 0) return new(true, Complete: true);
                        if (_invalid) { _invalid = false; _nativeCandidate = 0; return new(true, Rejected: true); }
                    }
                }
                return new(true);
            }
            if (!Active || _initiallyHeld.Count != 0) return default;
            if (up)
            {
                // 兼容只收到 PrtSc 松开消息的输入。已有组合仍按原来的按下/松开配对处理。
                if (key != NativeMethods.VK_SNAPSHOT || _owned.Count != 0 || _invalid || Key != 0)
                    return default;
                Key = key;
                Modifiers = 0;
                return new(true, Complete: true);
            }
            _owned.Add(key);
            if (Key != 0 || _invalid) return new(true);
            if (key == 0x1B) { Active = false; return new(true, Cancelled: true); }
            uint bit = ActionKeyboardBinding.ModifierOf(key);
            uint modifiers = 0;
            foreach (uint held in _owned) modifiers |= ActionKeyboardBinding.ModifierOf(held);
            if (bit != 0)
            {
                if ((bit & ActionKeyboardBinding.ExtendedMask) != 0)
                {
                    uint extended = modifiers & ActionKeyboardBinding.ExtendedMask;
                    _nativeCandidate = extended == bit && (modifiers & 15) != 0 ? key : 0;
                    _candidateModifiers = modifiers & 15;
                }
                return new(true);
            }
            _nativeCandidate = 0;
            if (!ActionKeyboardBinding.IsValid(modifiers, key)
                || modifiers == 0 && key is not (NativeMethods.VK_SNAPSHOT or (>= 0x70 and <= 0x7B)))
            { _invalid = true; return new(true); }
            Modifiers = modifiers; Key = key;
            return new(true);
        }

        internal void Cancel() => Active = false;

        internal bool Owns(uint key) => _owned.Contains(key);
    }

    private void Cancel()
    {
        if (!_state.Active) return;
        _state.Cancel(); KeepForDrain();
    }

    private void KeepForDrain()
    {
#if MACOS
        // 窗口级录制没有系统级吞键需要"排空"，取消即可交付（调用方收到 key=0 会还原原绑定）。
        Finish();
#else
        _cancelledAt = Stopwatch.GetTimestamp();
        if (_state.OwnedCount == 0) Finish();
        else lock (Draining) Draining.Add(this);
#endif
    }

    private void Finish()
    {
        if (_finished) return;
        _finished = true;
#if MACOS
        if (_avWindow != null)
        {
            if (_keyDown != null) _avWindow.RemoveHandler(Avalonia.Input.InputElement.KeyDownEvent, _keyDown);
            if (_keyUp != null) _avWindow.RemoveHandler(Avalonia.Input.InputElement.KeyUpEvent, _keyUp);
            if (_deactivatedHandler != null) _avWindow.Deactivated -= _deactivatedHandler;
            if (_closedHandler != null) _avWindow.Closed -= _closedHandler;
        }
        _avWindow = null;
        _modifierVk.Clear();
        _syntheticModifiers.Clear();
        _completed(_state.Active ? _state.Modifiers : 0, _state.Active ? _state.Key : 0);
#else
        if (_hook != 0) NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = 0; MousePrefixNative.KillTimer(_pump.Handle, 84);
        lock (Draining) Draining.Remove(this);
        _completed(_state.Active ? _state.Modifiers : 0, _state.Active ? _state.Key : 0); _pump.Dispose();
#endif
    }

    public void Dispose()
    {
        if (_finished) return;
#if MACOS
        Cancel();
#else
        _pump.InvokeOnPumpThread(() => { Cancel(); return true; });
#endif
    }
}
