using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenCaptureTool.Platform;

/// <summary>
/// macOS native bridge (ScreenCaptureKit / AppKit / Carbon / NSPasteboard).
/// Kept in the ScreenCaptureTool.Platform namespace so existing callers compile unchanged.
/// </summary>
public static class MacNative
{
    private const string LibName = "YuSnipMac";

    [StructLayout(LayoutKind.Sequential)]
    public struct YsmRect
    {
        public int X, Y, W, H;
        public Rectangle ToRectangle() => new(X, Y, W, H);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct YsmDisplay
    {
        public YsmRect Frame;
        public YsmRect Work;
        public double Scale;
        public int Primary;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Name;
    }

    [DllImport(LibName)] public static extern YsmRect ysm_get_virtual_screen();
    [DllImport(LibName)] public static extern int ysm_get_display_count();
    [DllImport(LibName)] public static extern int ysm_get_displays([Out] YsmDisplay[] outArr, int capacity);
    [DllImport(LibName)] public static extern YsmRect ysm_get_cursor_position();
    [DllImport(LibName)] public static extern unsafe byte* ysm_capture_screen(out int w, out int h, out int stride, [Out] byte[] errBuf, int errLen);
    [DllImport(LibName)] public static extern unsafe int ysm_capture_screen_into(IntPtr dst, int dstStride, out int w, out int h, [Out] byte[] errBuf, int errLen);
    [DllImport(LibName)] public static extern unsafe void ysm_free_buffer(byte* p);
    [DllImport(LibName)] public static extern int ysm_screen_capture_permission();
    [DllImport(LibName)] public static extern void ysm_request_screen_capture_permission();
    [DllImport(LibName)] public static extern int ysm_accessibility_permission();
    [DllImport(LibName)] public static extern void ysm_request_accessibility_permission();
    [DllImport(LibName)] public static extern int ysm_clipboard_set_png(byte[] pngBytes, int length);
    [DllImport(LibName)] public static extern int ysm_clipboard_set_text(string utf8);
    [DllImport(LibName)] private static extern int ysm_clipboard_set_file_drop(IntPtr paths, int count);
    public static bool SetClipboardFileDrop(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return false;
        var ptrs = new IntPtr[paths.Count];
        try
        {
            for (int i = 0; i < paths.Count; i++)
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(paths[i] ?? "");
            unsafe
            {
                fixed (IntPtr* p = ptrs)
                    return ysm_clipboard_set_file_drop((IntPtr)p, ptrs.Length) != 0;
            }
        }
        finally
        {
            foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }
    [DllImport(LibName)] public static extern IntPtr ysm_clipboard_get_text();
    [DllImport(LibName)] public static extern void ysm_free_string(IntPtr p);
    [DllImport(LibName)] public static extern uint ysm_clipboard_sequence();
    [DllImport(LibName)] public static extern int ysm_clipboard_has_image();
    [DllImport(LibName)] public static extern unsafe byte* ysm_clipboard_get_png(out int outLen);
    [DllImport(LibName)] public static extern IntPtr ysm_clipboard_get_html();
    public static byte[]? GetClipboardPng()
    {
        unsafe
        {
            byte* p = ysm_clipboard_get_png(out int len);
            if (p == null || len <= 0) return null;
            try
            {
                var bytes = new byte[len];
                Marshal.Copy((IntPtr)p, bytes, 0, len);
                return bytes;
            }
            finally { ysm_free_buffer(p); }
        }
    }
    public static string? GetClipboardHtml()
    {
        IntPtr p = ysm_clipboard_get_html();
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { ysm_free_string(p); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void YsmHotKeyCallback(uint id);
    private static YsmHotKeyCallback? s_hotKeyCallbackKeepAlive;
    private static Action<uint>? s_hotKeyHandler;

    /// <summary>
    /// Initializes the global hotkey tap. The managed trampoline is rooted statically for the
    /// process lifetime; passing a temporary lambda directly to native code lets the GC collect
    /// the delegate and the next hotkey press crashes with CallbackOnCollectedDelegate.
    /// </summary>
    public static int InitHotKeys(Action<uint> handler)
    {
        s_hotKeyHandler = handler;
        s_hotKeyCallbackKeepAlive ??= id => s_hotKeyHandler?.Invoke(id);
        return ysm_hotkey_init(s_hotKeyCallbackKeepAlive);
    }

    [DllImport(LibName)] public static extern int ysm_hotkey_init(YsmHotKeyCallback cb);
    [DllImport(LibName)] public static extern int ysm_hotkey_register(uint hotkeyId, uint modifiers, uint keyCode, out uint outRef);
    [DllImport(LibName)] public static extern int ysm_hotkey_unregister(uint refValue);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int YsmRightClickCallback(double x, double y);
    private static YsmRightClickCallback? s_rightClickCallbackKeepAlive;
    private static Func<double, double, bool>? s_rightClickHandler;

    public static int StartRightClickMonitor(Func<double, double, bool> handler)
    {
        s_rightClickHandler = handler;
        s_rightClickCallbackKeepAlive ??= (x, y) => s_rightClickHandler != null && s_rightClickHandler(x, y) ? 1 : 0;
        return ysm_right_click_monitor_start(s_rightClickCallbackKeepAlive);
    }

    public static void StopRightClickMonitor()
    {
        ysm_right_click_monitor_stop();
        s_rightClickHandler = null;
    }

    [DllImport(LibName)] public static extern int ysm_right_click_monitor_start(YsmRightClickCallback cb);
    [DllImport(LibName)] public static extern void ysm_right_click_monitor_stop();

    [DllImport(LibName)] public static extern void ysm_window_set_level(IntPtr nsWindow, int level);
    [DllImport(LibName)] public static extern int ysm_window_at_point(double x, double y, out double outX, out double outY, out double outW, out double outH);
    [DllImport(LibName)] public static extern int ysm_element_at_point(double x, double y, double[] outRects, int maxRects);
    [DllImport(LibName)] public static extern void ysm_window_set_click_through(IntPtr nsWindow, int enabled);
    [DllImport(LibName)] public static extern void ysm_window_set_non_activating(IntPtr nsWindow, int enabled);
    [DllImport(LibName)] public static extern void ysm_window_set_alpha(IntPtr nsWindow, double alpha);
    [DllImport(LibName)] public static extern void ysm_activate_app();
    [DllImport(LibName)] public static extern void ysm_beep();
    [DllImport(LibName)] public static extern int ysm_system_audio_available();
    [DllImport(LibName)] private static extern int ysm_system_audio_start(string utf8FifoPath, int sampleRate, int channels, [Out] byte[] errBuf, int errLen);
    [DllImport(LibName)] public static extern void ysm_system_audio_stop();
    [DllImport(LibName)] public static extern ulong ysm_system_audio_bytes_written();
    [DllImport(LibName)] public static extern ulong ysm_system_audio_frames_captured();
    [DllImport(LibName)] public static extern ulong ysm_system_audio_overruns();

    public static bool IsSystemAudioAvailable => ysm_system_audio_available() != 0;

    public static bool TryStartSystemAudio(string fifoPath, int sampleRate, int channels, out string error)
    {
        var err = new byte[512];
        int ok = ysm_system_audio_start(fifoPath, sampleRate, channels, err, err.Length);
        error = ok != 0 ? "" : Encoding.UTF8.GetString(err).TrimEnd('\0');
        if (ok != 0) return true;
        if (error.Length == 0) error = "ScreenCaptureKit 系统声音采集启动失败";
        return false;
    }

    [DllImport(LibName)] public static extern IntPtr ysm_audio_open(string utf8Path);
    [DllImport(LibName)] public static extern void ysm_audio_play(IntPtr handle);
    [DllImport(LibName)] public static extern void ysm_audio_pause(IntPtr handle);
    [DllImport(LibName)] public static extern void ysm_audio_stop(IntPtr handle);
    [DllImport(LibName)] public static extern void ysm_audio_seek(IntPtr handle, double seconds);
    [DllImport(LibName)] public static extern void ysm_audio_set_volume(IntPtr handle, float volume);
    [DllImport(LibName)] public static extern double ysm_audio_clock(IntPtr handle);
    [DllImport(LibName)] public static extern void ysm_audio_close(IntPtr handle);
    [DllImport(LibName)] public static extern void ysm_apply_accessory_policy_early();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void YsmStatusCallback(int button);
    private static YsmStatusCallback? s_statusCallbackKeepAlive;
    private static Action<int>? s_statusHandler;
    public static int InitStatusItem(Action<int> handler, string iconPath)
    {
        s_statusHandler = handler;
        s_statusCallbackKeepAlive ??= button => s_statusHandler?.Invoke(button);
        return ysm_status_item_create(s_statusCallbackKeepAlive, iconPath);
    }
    [DllImport(LibName)] public static extern void ysm_screen_safe_insets(out double top, out double left, out double bottom, out double right);
    public static (double Top, double Left, double Bottom, double Right) GetSafeAreaInsets()
    {
        ysm_screen_safe_insets(out double top, out double left, out double bottom, out double right);
        return (top, left, bottom, right);
    }

    [DllImport(LibName)] public static extern int ysm_status_item_create(YsmStatusCallback cb, string iconPath);
    [DllImport(LibName)] public static extern int ysm_status_item_get_rect(out double x, out double y, out double w, out double h);
    [DllImport(LibName)] public static extern int ysm_key_state(int vk);
    [DllImport(LibName)] public static extern int ysm_cursor_set(double x, double y);
    [DllImport(LibName)] public static extern int ysm_window_get_frame(IntPtr nsWindow, out double x, out double y, out double w, out double h);
    [DllImport(LibName)] public static extern int ysm_window_set_frame(IntPtr nsWindow, double x, double y, double w, double h);
    [DllImport(LibName)] public static extern int ysm_window_is_visible(IntPtr nsWindow);
    [DllImport(LibName)] public static extern void ysm_window_set_cloaked(IntPtr nsWindow, int cloaked);
    [DllImport(LibName)] public static extern void ysm_show_message(string title, string text);

    /// <summary>Places a borderless window over the full virtual screen, above the menu bar/Dock,
    /// on every Space including fullscreen apps, and makes it key. Coordinates are in global
    /// top-left screen points.</summary>
    [DllImport(LibName)] public static extern void ysm_window_set_overlay_frame(IntPtr nsWindow, double x, double y, double w, double h);
    [DllImport(LibName)] public static extern void ysm_overlay_present(IntPtr nsWindow, double x, double y, double w, double h);
    [DllImport(LibName)] public static extern void ysm_overlay_begin_text_input(IntPtr nsWindow);
    [DllImport(LibName)] public static extern void ysm_overlay_end_text_input(IntPtr nsWindow);

    public static void OverlayBeginTextInput(IntPtr nsWindow) => ysm_overlay_begin_text_input(nsWindow);
    public static void OverlayEndTextInput(IntPtr nsWindow) => ysm_overlay_end_text_input(nsWindow);

    /// <summary>
    /// Capture the full virtual screen into a 32bpp ARGB System.Drawing.Bitmap.
    /// Note: GDI+ itself is unavailable on macOS; this factory is used only when a
    /// libgdiplus-compatible shim is supplied. For pure-managed capture use <see cref="CaptureBgra"/>.
    /// </summary>
    public static unsafe (byte[] Bgra, int Width, int Height, int Stride) CaptureBgra()
    {
        var err = new byte[256];
        byte* p = ysm_capture_screen(out int w, out int h, out int stride, err, err.Length);
        if (p == null)
        {
            string msg = Encoding.UTF8.GetString(err).TrimEnd('\0');
            throw new InvalidOperationException("macOS screen capture failed: " + msg);
        }
        try
        {
            int len = checked(stride * h);
            byte[] bytes = new byte[len];
            fixed (byte* dst = bytes)
                Buffer.MemoryCopy(p, dst, len, len);
            return (bytes, w, h, stride);
        }
        finally { ysm_free_buffer(p); }
    }

    [DllImport(LibName)] public static extern unsafe int ysm_capture_region_into(
        int x, int y, int w, int h, int includeCursor, byte* dst, int dstStride, byte[] errBuf, int errLen);

    public static unsafe bool CaptureRegionInto(IntPtr dst, int dstStride, Rectangle region, bool includeCursor, byte[] errBuf)
    {
        if (dst == IntPtr.Zero) return false;
        int rc = ysm_capture_region_into(region.X, region.Y, region.Width, region.Height,
            includeCursor ? 1 : 0, (byte*)dst, dstStride, errBuf, errBuf.Length);
        return rc != 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void YsmRecordInputCallback(int kind, int a, int b, double x, double y);
    private static YsmRecordInputCallback? s_recordInputCallbackKeepAlive;
    private static Action<int, int, int, double, double>? s_recordInputHandler;
    private static (Rectangle Frame, Rectangle Pixels, double Scale)[] s_recordInputDisplays = Array.Empty<(Rectangle, Rectangle, double)>();
    private static double s_recordInputPrimaryScale = 1.0;

    /// <summary>
    /// Start the listen-only macOS input tap used for recording keycaps and click ripples.
    /// The handler receives: kind 1/2=key down/up (a=Win32 VK), 3/4=mouse down/up (a=button 0/1/2),
    /// 5=mouse move, 6=wheel (a=delta); x/y are screen physical pixels.
    /// </summary>
    public static bool StartRecordInputMonitor(Action<int, int, int, double, double> handler)
    {
        s_recordInputHandler = handler;
        var src = GetDisplays();
        var snap = new (Rectangle Frame, Rectangle Pixels, double Scale)[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var d = src[i];
            double scale = d.Scale > 0 ? d.Scale : 1.0;
            snap[i] = (d.Frame, GetDisplayPixelRect(d.Frame, scale), scale);
        }
        s_recordInputDisplays = snap;
        s_recordInputPrimaryScale = GetPrimaryScale();
        s_recordInputCallbackKeepAlive ??= (kind, a, b, x, y) =>
        {
            try
            {
                var (px, py) = ConvertRecordPointToPixels(x, y);
                s_recordInputHandler?.Invoke(kind, a, b, px, py);
            }
            catch { }
        };
        return ysm_record_input_start(s_recordInputCallbackKeepAlive) != 0;
    }

    public static void StopRecordInputMonitor()
    {
        ysm_record_input_stop();
        s_recordInputHandler = null;
        s_recordInputDisplays = Array.Empty<(Rectangle, Rectangle, double)>();
    }

    private static (double X, double Y) ConvertRecordPointToPixels(double x, double y)
    {
        for (int i = 0; i < s_recordInputDisplays.Length; i++)
        {
            var d = s_recordInputDisplays[i];
            if (x >= d.Frame.Left && x < d.Frame.Right && y >= d.Frame.Top && y < d.Frame.Bottom)
                return (d.Pixels.Left + (x - d.Frame.Left) * d.Scale,
                        d.Pixels.Top + (y - d.Frame.Top) * d.Scale);
        }
        double s = s_recordInputPrimaryScale > 0 ? s_recordInputPrimaryScale : 1.0;
        return (x * s, y * s);
    }

    [DllImport(LibName)] public static extern int ysm_record_input_start(YsmRecordInputCallback cb);
    [DllImport(LibName)] public static extern void ysm_record_input_stop();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void YsmScrollCallback(int dx, int dy, int shiftDown);
    private static YsmScrollCallback? s_scrollCallbackKeepAlive;
    private static Action<int, int, bool>? s_scrollHandler;

    public static int StartScrollMonitor(Action<int, int, bool> handler)
    {
        s_scrollHandler = handler;
        s_scrollCallbackKeepAlive ??= (dx, dy, shift) => s_scrollHandler?.Invoke(dx, dy, shift != 0);
        return ysm_scroll_monitor_start(s_scrollCallbackKeepAlive);
    }

    public static void StopScrollMonitor()
    {
        ysm_scroll_monitor_stop();
        s_scrollHandler = null;
    }

    [DllImport(LibName)] public static extern int ysm_scroll_monitor_start(YsmScrollCallback cb);
    [DllImport(LibName)] public static extern void ysm_scroll_monitor_stop();
    [DllImport(LibName)] public static extern int ysm_post_scroll_wheel(int horizontal, int delta);

    /// <summary>
    /// 投递一条 Win32 <c>INPUT</c>（动作模块的键盘/鼠标注入）。<paramref name="type"/> 1=键盘（<paramref name="keyFlags"/>：
    /// 0x2 松开、0x4 Unicode 且 <paramref name="scan"/> 为 UTF-16 码元），0=鼠标（<paramref name="mouseFlags"/> 为 MOUSEEVENTF_* 位）。
    /// 返回 1 已投递 / 0 无法映射或创建失败 / -1 缺少「辅助功能」权限。
    /// </summary>
    [DllImport(LibName)] public static extern int ysm_post_input(int type, uint vk, uint scan, uint keyFlags,
        int dx, int dy, int mouseData, uint mouseFlags);
    [DllImport(LibName)] public static extern uint ysm_map_vk(uint vk);

    [DllImport(LibName)] public static extern int ysm_region_stream_start(int x, int y, int w, int h, int fps, byte[] errBuf, int errLen);
    [DllImport(LibName)] public static extern void ysm_region_stream_stop();
    // 1 = frame copied, 0 = no new frame within the timeout (idle screen), -1 = stream stopped/failed.
    [DllImport(LibName)] public static extern unsafe int ysm_region_stream_read_next(byte* dst, int dstStride, int timeoutMs, out ulong outFrameId);
    [DllImport(LibName)] public static extern void ysm_region_stream_stats(out ulong written, out ulong read, out ulong dropped, out ulong latest, out ulong sizeMismatch);

    public static unsafe bool StartRegionStream(Rectangle region, int fps, byte[] errBuf)
        => ysm_region_stream_start(region.X, region.Y, region.Width, region.Height, fps, errBuf, errBuf.Length) != 0;

    public static void StopRegionStream() => ysm_region_stream_stop();

    /// <summary>Frame counters of the native capture ring, for the end-of-session pipeline log.</summary>
    public static (ulong Written, ulong Read, ulong Dropped, ulong Latest, ulong SizeMismatch) GetRegionStreamStats()
    {
        ysm_region_stream_stats(out ulong w, out ulong r, out ulong d, out ulong l, out ulong m);
        return (w, r, d, l, m);
    }

    public enum RegionFrameResult { Idle, Frame, Stopped }

    /// <summary>
    /// Blocks up to <paramref name="timeoutMs"/> for the next stream frame in capture order and copies it
    /// into <paramref name="dst"/>. Every delivered frame is returned exactly once, so a slow consumer
    /// sees consecutive scroll positions instead of just the newest one.
    /// </summary>
    public static unsafe RegionFrameResult ReadNextRegionFrame(IntPtr dst, int dstStride, int timeoutMs, out ulong frameId)
    {
        frameId = 0;
        if (dst == IntPtr.Zero) return RegionFrameResult.Stopped;
        int rc = ysm_region_stream_read_next((byte*)dst, dstStride, timeoutMs, out ulong id);
        if (rc == 1) { frameId = id; return RegionFrameResult.Frame; }
        return rc == 0 ? RegionFrameResult.Idle : RegionFrameResult.Stopped;
    }

    public static IReadOnlyList<(Rectangle Frame, Rectangle Work, double Scale, bool Primary, string Name)> GetDisplays()
    {
        int count = ysm_get_display_count();
        var list = new List<(Rectangle, Rectangle, double, bool, string)>();
        if (count <= 0) return list;
        var arr = new YsmDisplay[count];
        int n = ysm_get_displays(arr, count);
        for (int i = 0; i < n; i++)
            list.Add((arr[i].Frame.ToRectangle(), arr[i].Work.ToRectangle(), arr[i].Scale, arr[i].Primary != 0, arr[i].Name));
        return list;
    }

    public static Rectangle GetDisplayPixelRect(Rectangle pointRect, double scale)
    {
        if (scale <= 0) scale = 1.0;
        int x = (int)Math.Round(pointRect.X * scale);
        int y = (int)Math.Round(pointRect.Y * scale);
        int w = (int)Math.Round(pointRect.Width * scale);
        int h = (int)Math.Round(pointRect.Height * scale);
        return new Rectangle(x, y, w, h);
    }

    public static double GetPrimaryScale()
    {
        var displays = GetDisplays();
        foreach (var d in displays) if (d.Primary && d.Scale > 0) return d.Scale;
        return displays.Count > 0 && displays[0].Scale > 0 ? displays[0].Scale : 1.0;
    }

    public static Rectangle GetVirtualScreenPixels()
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var d in GetDisplays())
        {
            var r = GetDisplayPixelRect(d.Frame, d.Scale);
            if (r.Left < minX) minX = r.Left;
            if (r.Top < minY) minY = r.Top;
            if (r.Right > maxX) maxX = r.Right;
            if (r.Bottom > maxY) maxY = r.Bottom;
        }
        if (minX == int.MaxValue) return Rectangle.Empty;
        return Rectangle.FromLTRB(minX, minY, maxX, maxY);
    }

    public static double ScaleAtPixel(double px, double py)
    {
        var displays = GetDisplays();
        foreach (var d in displays)
        {
            var r = GetDisplayPixelRect(d.Frame, d.Scale);
            if (px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom && d.Scale > 0) return d.Scale;
        }
        return GetPrimaryScale();
    }

    public static double ScaleAtPoint(double x, double y)
    {
        foreach (var d in GetDisplays())
            if (x >= d.Frame.Left && x < d.Frame.Right && y >= d.Frame.Top && y < d.Frame.Bottom && d.Scale > 0)
                return d.Scale;
        return GetPrimaryScale();
    }

    /// <summary>Convert global top-left physical pixels to AppKit/Avalonia logical points.</summary>
    public static (double X, double Y) PixelsToPoints(double px, double py)
    {
        foreach (var d in GetDisplays())
        {
            var r = GetDisplayPixelRect(d.Frame, d.Scale);
            if (px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom && d.Scale > 0)
                return (d.Frame.X + (px - r.Left) / d.Scale, d.Frame.Y + (py - r.Top) / d.Scale);
        }
        double s = GetPrimaryScale();
        return (px / s, py / s);
    }

    /// <summary>Convert global top-left logical points to physical pixels.</summary>
    public static (double X, double Y) PointsToPixels(double px, double py)
    {
        foreach (var d in GetDisplays())
        {
            if (px >= d.Frame.Left && px < d.Frame.Right && py >= d.Frame.Top && py < d.Frame.Bottom && d.Scale > 0)
            {
                var r = GetDisplayPixelRect(d.Frame, d.Scale);
                return (r.Left + (px - d.Frame.Left) * d.Scale, r.Top + (py - d.Frame.Top) * d.Scale);
            }
        }
        double s = GetPrimaryScale();
        return (px * s, py * s);
    }

    public static string? GetClipboardText()
    {
        IntPtr p = ysm_clipboard_get_text();
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { ysm_free_string(p); }
    }

    public static void SetClipboardPng(Stream png)
    {
        using var ms = new MemoryStream();
        png.CopyTo(ms);
        byte[] data = ms.ToArray();
        if (ysm_clipboard_set_png(data, data.Length) == 0)
            throw new InvalidOperationException("NSPasteboard PNG write failed");
    }
}
