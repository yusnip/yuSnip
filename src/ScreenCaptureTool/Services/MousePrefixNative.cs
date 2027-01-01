using System;
using System.Runtime.InteropServices;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Services;

/// <summary>引导键录制、补发共享的原生事件及上下文出口。</summary>
internal static class MousePrefixNative
{
    internal readonly record struct Context(nint Foreground, nint Focus, uint Thread, nint Layout);
    internal readonly record struct MouseContext(nint RootWindow, uint ProcessId);
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeMethods.RECT CaretRect;
    }

    private static readonly uint CurrentIntegrity = Integrity((uint)Environment.ProcessId);
    private static uint _cachedIntegrityPid;
    private static uint _cachedIntegrityLevel;
    private static long _cachedIntegrityTick;

    internal static Context ReadContext()
    {
        nint foreground = NativeMethods.GetForegroundWindow();
        uint thread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        GuiInfo gui = new() { Size = (uint)Marshal.SizeOf<GuiInfo>() };
        if (foreground == 0 || thread == 0 || !GetGUIThreadInfo(thread, ref gui) || (gui.Flags & 0x1E) != 0) return default;
        // 桌面、任务栏、部分 UWP/Electron 窗口在焦点切换瞬间可能返回 Focus=0，回退到 Active 或前台窗口。
        nint focus = gui.Focus != 0 ? gui.Focus : (gui.Active != 0 ? gui.Active : foreground);
        return new(foreground, focus, thread, GetKeyboardLayout(thread));
    }

    internal static bool IsInMenuOrMoveSize()
    {
        nint foreground = NativeMethods.GetForegroundWindow();
        uint thread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        GuiInfo gui = new() { Size = (uint)Marshal.SizeOf<GuiInfo>() };
        return foreground != 0 && thread != 0 && GetGUIThreadInfo(thread, ref gui) && (gui.Flags & 0x1E) != 0;
    }

    internal static MouseContext ReadMouseContext(int x, int y)
    {
        nint hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT_INT { X = x, Y = y });
        if (hit == 0) return default;
        uint thread = NativeMethods.GetWindowThreadProcessId(hit, out uint process);
        if (thread == 0 || process == 0) return default;
        nint root = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT);
        if (root == 0) root = hit;
        return new(root, process);
    }

    internal static bool CanReplay(Context context)
    {
        if (context == default) return false;
        NativeMethods.GetWindowThreadProcessId(context.Foreground, out uint process);
        return CanReplayProcess(process);
    }

    internal static bool CanReplayProcess(uint process)
    {
        if (process == 0 || CurrentIntegrity == 0) return false;
        long now = Environment.TickCount64;
        uint target;
        if (process == _cachedIntegrityPid && now - _cachedIntegrityTick < 2000 && _cachedIntegrityLevel != 0)
        {
            target = _cachedIntegrityLevel;
        }
        else
        {
            target = Integrity(process);
            if (target != 0)
            {
                _cachedIntegrityPid = process;
                _cachedIntegrityLevel = target;
                _cachedIntegrityTick = now;
            }
        }
        return target != 0 && target <= CurrentIntegrity;
    }

    private static uint Integrity(uint process)
    {
        nint handle = NativeMethods.OpenProcess(0x1000, false, process);
        if (handle == 0) return 0;
        nint token = 0, buffer = 0;
        try
        {
            if (!NativeMethods.OpenProcessToken(handle, 8, out token)) return 0;
            GetTokenInformation(token, 25, 0, 0, out int size);
            if (size <= 0 || size > 65536) return 0;
            buffer = Marshal.AllocHGlobal(size);
            if (!GetTokenInformation(token, 25, buffer, size, out _)) return 0;
            nint sid = Marshal.ReadIntPtr(buffer);
            byte count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            return count == 0 ? 0 : (uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
        }
        finally
        {
            if (buffer != 0) Marshal.FreeHGlobal(buffer);
            if (token != 0) NativeMethods.CloseHandle(token);
            NativeMethods.CloseHandle(handle);
        }
    }

    internal static ActionMouseKey Key(NativeMethods.KBDLLHOOKSTRUCT data) => new(data.vkCode, data.scanCode, (data.flags & 1) != 0);
    internal static NativeMethods.INPUT Keyboard(NativeMethods.KBDLLHOOKSTRUCT data, bool up)
    {
        // Pause／Break／PrintScreen 有特殊多字节序列；左／右 Win 直接携带精确 VK 与 EXTENDED 标志，
        // 避免个别驱动或远程会话未置 E0 位时 KEYEVENTF_SCANCODE(0x5B) 被错译成 0xF1。
        bool isWinKey = data.vkCode is 0x5B or 0x5C;
        bool scan = data.scanCode != 0 && !isWinKey && data.vkCode is not (0x13 or 0x03 or 0x2C);
        bool extended = isWinKey || (data.flags & 1) != 0;
        return new() { type = NativeMethods.INPUT_KEYBOARD, U = new() { ki = new()
        {
            wVk = (ushort)(scan ? 0 : data.vkCode), wScan = (ushort)data.scanCode,
            dwFlags = (scan ? 8u : 0u) | (extended ? 1u : 0) | (up ? 2u : 0),
        } } };
    }

    internal static NativeMethods.INPUT Mouse(int message, NativeMethods.MSLLHOOKSTRUCT data)
    {
        // 延迟的按钮／滚轮仍须落在原事件的物理坐标，不能误点补发时的新指针位置。
        uint flags = message switch { 0x201 => 2, 0x202 => 4, 0x204 => 8, 0x205 => 16,
            0x207 => 32, 0x208 => 64, 0x20B => 128, 0x20C => 256, 0x20A => 0x800, 0x20E => 0x1000, _ => 0 };
        var input = AbsoluteMouse(data.pt.X, data.pt.Y);
        input.U.mi.dwFlags |= flags;
        input.U.mi.mouseData = message is 0x20B or 0x20C ? data.mouseData >> 16 : message is 0x20A or 0x20E ? (uint)(int)(short)(data.mouseData >> 16) : 0;
        if (flags == 0) input.U.mi.dwFlags = 0;
        return input;
    }

    private static NativeMethods.INPUT AbsoluteMouse(int x, int y)
    {
        // LL 鼠标点为物理像素；度量不能受调用线程的 DPI 虚拟化影响。
        nint previousDpi = SetThreadDpiAwarenessContext(-4);
        try
        {
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = Math.Max(1, GetSystemMetrics(78)), height = Math.Max(1, GetSystemMetrics(79));
        return new() { U = new() { mi = new() { dx = (int)Math.Clamp(((long)x - left) * 65536 / width + 65536 / (width * 2L), 0, 65535),
            dy = (int)Math.Clamp(((long)y - top) * 65536 / height + 65536 / (height * 2L), 0, 65535), dwFlags = 0xC001 } } };
        }
        finally { if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi); }
    }

    internal static bool TryGetPhysicalCursorPos(out System.Drawing.Point point)
    {
        if (GetPhysicalCursorPos(out var raw)) { point = new(raw.X, raw.Y); return true; }
        point = default;
        return false;
    }

    internal static void ReadKeyboardRepeatTiming(out int delayMs, out int intervalMs)
    {
        const uint SPI_GETKEYBOARDSPEED = 0x000A;
        const uint SPI_GETKEYBOARDDELAY = 0x0016;
        delayMs = SystemParametersInfo(SPI_GETKEYBOARDDELAY, 0, out int delay, 0)
            ? (Math.Clamp(delay, 0, 3) + 1) * 250
            : 1000;
        intervalMs = SystemParametersInfo(SPI_GETKEYBOARDSPEED, 0, out int speed, 0)
            ? (int)Math.Round(400.0 - Math.Clamp(speed, 0, 31) * (367.0 / 31.0))
            : 100;
    }

    internal static uint SendRestoringPointer(NativeMethods.INPUT[] inputs)
    {
        bool mouse = Array.Exists(inputs, input => input.type == 0);
        if (!mouse || !GetPhysicalCursorPos(out var current)) return Send(inputs);
        var batch = new NativeMethods.INPUT[inputs.Length + 1]; inputs.CopyTo(batch, 0);
        // 只补发离散事件；最后恢复入队期间真实指针已经到达的位置，不冒充额外确认。
        batch[^1] = AbsoluteMouse(current.X, current.Y);
        uint sent = Send(batch);
        return Math.Min(sent, (uint)inputs.Length);
    }

    internal static uint Send(NativeMethods.INPUT[] inputs) => inputs.Length == 0 ? 0
        : NativeMethods.SendInput((uint)inputs.Length, ref inputs[0], Marshal.SizeOf<NativeMethods.INPUT>());

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetPhysicalCursorPos(out NativeMethods.POINT point);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);
    [DllImport("advapi32.dll")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32.dll")] private static extern nint GetSidSubAuthority(nint sid, uint index);
    [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(nint token, int kind, nint buffer, int length, out int size);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] internal static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);
    [DllImport("user32.dll")] internal static extern bool KillTimer(nint window, nuint id);
}
