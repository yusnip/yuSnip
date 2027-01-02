using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Services;

/// <summary>只补充普通辅助键与鼠标键的物理状态；不屏蔽传统输入，不执行窗口或脚本操作。</summary>
internal sealed class SharedKeyboardInput : IDisposable
{
    private const int StackBufferLimit = 128;

    private readonly nint _window;
    private readonly Action<ActionMouseKey, bool> _observe;
    private readonly Action<ActionMouseButton, bool>? _observeMouse;
    private bool _registered;
    private bool _mouseRegistered;
    private bool _draining;
    internal bool IsKeyboardRegistered => _registered;
    internal bool IsMouseRegistered => _mouseRegistered;
    internal long RegisteredAtTick;
    internal readonly HashSet<uint> Held = [];
    internal readonly Dictionary<uint, ActionMouseKey> HeldKeys = [];
    internal readonly Dictionary<uint, long> HeldLastDownTick = [];
    internal readonly HashSet<uint> Handled = [];
    internal readonly HashSet<uint> SeenByHook = [];
    internal readonly HashSet<ActionMouseButton> MouseHeld = [];
    internal readonly Dictionary<uint, (ActionDefinition Action, MousePrefixNative.Context Context)> Pending = [];

    internal SharedKeyboardInput(nint window, Action<ActionMouseKey, bool> observe, Action<ActionMouseButton, bool>? observeMouse = null)
    { _window = window; _observe = observe; _observeMouse = observeMouse; }

    internal void Configure(bool enabled)
    {
        if (_registered == enabled) return;
        if (!enabled && _registered)
            Drain((uint)Environment.TickCount64);
        var device = new Device { UsagePage = 1, Usage = 6, Flags = enabled ? 0x100u : 1u, Target = enabled ? _window : 0 };
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<Device>()))
        {
            AppLogger.Warn("共享键盘物理监听" + (enabled ? "注册" : "移除") + "失败，错误码：" + Marshal.GetLastWin32Error());
            return;
        }
        _registered = enabled;
        RegisteredAtTick = enabled ? Environment.TickCount64 : 0;
        Held.Clear(); HeldKeys.Clear(); HeldLastDownTick.Clear(); Pending.Clear(); Handled.Clear(); SeenByHook.Clear();
    }

    internal void ClearTransientState()
    {
        Held.Clear();
        HeldKeys.Clear();
        HeldLastDownTick.Clear();
        Pending.Clear();
        Handled.Clear();
        SeenByHook.Clear();
        MouseHeld.Clear();
    }

    /// <summary>休眠唤醒或解锁后重新注册已启用的 Raw Input 设备，避免驱动/HID 重置后收不到物理事件。</summary>
    internal void ForceReRegister()
    {
        if (_registered)
        {
            var removeKb = new Device { UsagePage = 1, Usage = 6, Flags = 1u, Target = 0 };
            RegisterRawInputDevices(ref removeKb, 1, (uint)Marshal.SizeOf<Device>());
            var addKb = new Device { UsagePage = 1, Usage = 6, Flags = 0x100u, Target = _window };
            if (!RegisterRawInputDevices(ref addKb, 1, (uint)Marshal.SizeOf<Device>()))
            {
                _registered = false;
                RegisteredAtTick = 0;
                AppLogger.Warn("共享键盘物理监听重注册失败，错误码：" + Marshal.GetLastWin32Error());
            }
            else
            {
                RegisteredAtTick = Environment.TickCount64;
            }
            Held.Clear(); HeldKeys.Clear(); HeldLastDownTick.Clear(); Pending.Clear(); Handled.Clear(); SeenByHook.Clear();
        }
        if (_mouseRegistered)
        {
            var removeMouse = new Device { UsagePage = 1, Usage = 2, Flags = 1u, Target = 0 };
            RegisterRawInputDevices(ref removeMouse, 1, (uint)Marshal.SizeOf<Device>());
            var addMouse = new Device { UsagePage = 1, Usage = 2, Flags = 0x100u, Target = _window };
            if (!RegisterRawInputDevices(ref addMouse, 1, (uint)Marshal.SizeOf<Device>()))
            {
                _mouseRegistered = false;
                AppLogger.Warn("共享鼠标物理监听重注册失败，错误码：" + Marshal.GetLastWin32Error());
            }
            MouseHeld.Clear();
        }
    }

    internal void ConfigureMouse(bool enabled)
    {
        if (_mouseRegistered == enabled) return;
        var device = new Device { UsagePage = 1, Usage = 2, Flags = enabled ? 0x100u : 1u, Target = enabled ? _window : 0 };
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<Device>()))
        {
            AppLogger.Warn("共享鼠标物理监听" + (enabled ? "注册" : "移除") + "失败，错误码：" + Marshal.GetLastWin32Error());
            return;
        }
        _mouseRegistered = enabled;
        MouseHeld.Clear();
    }

    internal bool TryMatchHeldKey(ActionMouseKey prefix, out uint matchedVk)
    {
        foreach (var pair in HeldKeys)
        {
            if (prefix.Matches(pair.Value))
            {
                matchedVk = pair.Key;
                return true;
            }
        }
        matchedVk = 0;
        return false;
    }

    internal bool HasOtherNormalHeldKey(uint excludeVk)
    {
        foreach (var pair in HeldKeys)
        {
            if (pair.Key != excludeVk && pair.Value.ModifierMask == 0)
                return true;
        }
        return false;
    }

    internal uint Modifiers
    {
        get { uint value = 0; foreach (uint key in Held) value |= ActionKeyboardBinding.ModifierOf(key); return value; }
    }

    /// <summary>
    /// 读取单个 Raw Input 包。小包使用栈缓冲消除高频鼠标移动时的堆分配。
    /// 返回 true 表示读取到了键盘事件或鼠标按键变化，false 表示纯鼠标移动或已忽略包。
    /// </summary>
    internal unsafe bool Read(nint input)
    {
        if (!_registered && !_mouseRegistered) return false;
        uint header = (uint)Marshal.SizeOf<Header>();
        byte* stackBuffer = stackalloc byte[StackBufferLimit];
        uint size = StackBufferLimit;
        uint copied = GetRawInputData(input, 0x10000003, (nint)stackBuffer, ref size, header);
        if (copied != uint.MaxValue)
        {
            if (copied < header + 16) return false;
            return ReadFromBuffer((nint)stackBuffer, copied, header);
        }

        size = 0;
        if (GetRawInputData(input, 0x10000003, 0, ref size, header) == uint.MaxValue || size < header + 16 || size > 4096)
            return false;

        nint buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(input, 0x10000003, buffer, ref size, header) != size) return false;
            return ReadFromBuffer(buffer, size, header);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private unsafe bool ReadFromBuffer(nint buffer, uint size, uint header)
    {
        Header source = *(Header*)buffer;
        // SendInput 也可生成 Device=0 的 Raw Input，不能把模拟／恢复流当成物理按住状态。
        if (source.Device == 0) return false;
        if (source.Type == 1 && _registered)
        {
            Keyboard key = *(Keyboard*)(buffer + (int)header);
            if (key.VirtualKey is 0 or 0xFF) return false;
            uint vk = key.VirtualKey;
            bool extended = (key.Flags & 2) != 0;
            // Raw Input 的左右修饰键共用 VK，使用扫描码和 E0 位还原身份。
            if (vk == 0x10) vk = key.ScanCode == 0x36 ? 0xA1u : 0xA0u;
            if (vk == 0x11) vk = extended ? 0xA3u : 0xA2u;
            if (vk == 0x12) vk = extended ? 0xA5u : 0xA4u;
            _observe(new ActionMouseKey(vk, key.ScanCode, extended), (key.Flags & 1) != 0);
            return true;
        }
        if (source.Type == 0 && _mouseRegistered && size >= header + 24)
        {
            RawMouse mouse = *(RawMouse*)(buffer + (int)header);
            ushort flags = mouse.ButtonFlags;
            if ((flags & 0x03FF) == 0) return false;
            if ((flags & 0x0001) != 0) _observeMouse?.Invoke(ActionMouseButton.Left, false);
            if ((flags & 0x0002) != 0) _observeMouse?.Invoke(ActionMouseButton.Left, true);
            if ((flags & 0x0004) != 0) _observeMouse?.Invoke(ActionMouseButton.Right, false);
            if ((flags & 0x0008) != 0) _observeMouse?.Invoke(ActionMouseButton.Right, true);
            if ((flags & 0x0010) != 0) _observeMouse?.Invoke(ActionMouseButton.Middle, false);
            if ((flags & 0x0020) != 0) _observeMouse?.Invoke(ActionMouseButton.Middle, true);
            if ((flags & 0x0040) != 0) _observeMouse?.Invoke(ActionMouseButton.X1, false);
            if ((flags & 0x0080) != 0) _observeMouse?.Invoke(ActionMouseButton.X1, true);
            if ((flags & 0x0100) != 0) _observeMouse?.Invoke(ActionMouseButton.X2, false);
            if ((flags & 0x0200) != 0) _observeMouse?.Invoke(ActionMouseButton.X2, true);
            return true;
        }
        return false;
    }

    /// <summary>钩子先于队列消息到达时，只补读截至当前事件的原始输入，不等待未来事件。</summary>
    internal void Drain(uint throughTime)
    {
        if ((!_registered && !_mouseRegistered) || _draining) return;
        _draining = true;
        try
        {
            int actionable = 0;
            for (int total = 0; total < 256 && actionable < 32 && PeekMessageW(out var next, _window, 0xFF, 0xFF, 0); total++)
            {
                if (unchecked((int)(next.time - throughTime)) > 0) break;
                if (!PeekMessageW(out next, _window, 0xFF, 0xFF, 1)) break;
                if (Read(next.lParam)) actionable++;
                NativeMethods.DefWindowProcW(next.hwnd, next.message, next.wParam, next.lParam);
            }
        }
        finally { _draining = false; }
    }

    public void Dispose()
    {
        Configure(false);
        ConfigureMouse(false);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Device { public ushort UsagePage, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)] private struct Header { public uint Type, Size; public nint Device, Parameter; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort ScanCode, Flags, Reserved, VirtualKey; public uint Message, Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public ushort ButtonData;
    }
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(ref Device devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(nint input, uint command, nint buffer, ref uint size, uint header);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out NativeMethods.MSG message, nint window, uint first, uint last, uint remove);
}
