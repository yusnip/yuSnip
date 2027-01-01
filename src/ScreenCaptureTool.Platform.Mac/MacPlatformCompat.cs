using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace ScreenCaptureTool.Platform;

/// <summary>
/// macOS implementation of ScreenCaptureTool.Platform native surface.
/// Only the subset required by the cross-platform Core/UI code is implemented here;
/// unsupported Windows-only features return safe defaults so the app can still start.
/// </summary>
public static class MonitorHelper
{
    public static Rectangle GetVirtualScreenRect() => MacNative.GetVirtualScreenPixels();
    public static IReadOnlyList<Rectangle> GetMonitorRects()
    {
        var list = new List<Rectangle>();
        foreach (var d in MacNative.GetDisplays()) list.Add(MacNative.GetDisplayPixelRect(d.Frame, d.Scale));
        return list;
    }
    public static Rectangle GetWorkAreaUnion()
    {
        var rects = GetWorkAreaRects();
        if (rects.Count == 0) return GetVirtualScreenRect();
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var r in rects) { minX = Math.Min(minX, r.X); minY = Math.Min(minY, r.Y); maxX = Math.Max(maxX, r.Right); maxY = Math.Max(maxY, r.Bottom); }
        return Rectangle.FromLTRB(minX, minY, maxX, maxY);
    }
    public static IReadOnlyList<Rectangle> GetWorkAreaRects()
    {
        var list = new List<Rectangle>();
        foreach (var d in MacNative.GetDisplays()) list.Add(MacNative.GetDisplayPixelRect(d.Work, d.Scale));
        return list;
    }
    public static bool IsRegionOnSingleMonitor(Rectangle region)
    {
        foreach (var d in MacNative.GetDisplays())
            if (MacNative.GetDisplayPixelRect(d.Frame, d.Scale).Contains(region)) return true;
        return false;
    }
    public static Rectangle GetMonitorAtCursor()
    {
        var p = MacNative.ysm_get_cursor_position();
        var (px, py) = MacNative.PointsToPixels(p.X, p.Y);
        foreach (var d in MacNative.GetDisplays())
            if (MacNative.GetDisplayPixelRect(d.Frame, d.Scale).Contains((int)px, (int)py))
                return MacNative.GetDisplayPixelRect(d.Frame, d.Scale);
        return GetVirtualScreenRect();
    }
    public static Rectangle GetPrimaryMonitor()
    {
        foreach (var d in MacNative.GetDisplays()) if (d.Primary) return MacNative.GetDisplayPixelRect(d.Frame, d.Scale);
        return GetVirtualScreenRect();
    }
    public static (Rectangle rect, string device, bool primary)? GetMonitorInfoAtPoint(int x, int y)
    {
        foreach (var d in MacNative.GetDisplays())
        {
            var r = MacNative.GetDisplayPixelRect(d.Frame, d.Scale);
            if (r.Contains(x, y)) return (r, d.Name, d.Primary);
        }
        return null;
    }
    public static (Rectangle monitor, Rectangle work) GetMonitorAndWorkAreaForRegion(Rectangle region)
    {
        foreach (var d in MacNative.GetDisplays())
        {
            var r = MacNative.GetDisplayPixelRect(d.Frame, d.Scale);
            if (r.Contains(region)) return (r, MacNative.GetDisplayPixelRect(d.Work, d.Scale));
        }
        return (GetVirtualScreenRect(), GetWorkAreaUnion());
    }
    public static int GetMaxDisplayFrequency() => 60;
}

public static class DpiHelper
{
    public static double GetSystemDpi()
    {
        foreach (var d in MacNative.GetDisplays()) if (d.Primary) return 96.0 * d.Scale;
        return 96.0;
    }
    public static double GetDpiForWindow(IntPtr hwnd) => GetSystemDpi();
    public static double GetScaleForPoint(int x, int y) => MacNative.ScaleAtPixel(x, y);
    public static double GetSystemScale() => DpiToScale(GetSystemDpi());
    public static double GetScaleForWindow(IntPtr hwnd) => GetSystemScale();
    public static double DpiToScale(double dpi) => dpi / 96.0;
    public static PointF PhysicalToDip(Point physicalPoint, Point originPhysical, double scale)
        => new((float)((physicalPoint.X - originPhysical.X) / scale), (float)((physicalPoint.Y - originPhysical.Y) / scale));
    public static RectangleF PhysicalToDip(Rectangle physicalRect, Point originPhysical, double scale)
        => new(PhysicalToDip(physicalRect.Location, originPhysical, scale), new SizeF(physicalRect.Width / (float)scale, physicalRect.Height / (float)scale));
    public static Point DipToPhysical(PointF dipPoint, Point originPhysical, double scale)
        => new((int)Math.Round(dipPoint.X * scale) + originPhysical.X, (int)Math.Round(dipPoint.Y * scale) + originPhysical.Y);
    public static Rectangle DipToPhysical(RectangleF dipRect, Point originPhysical, double scale)
        => new(DipToPhysical(dipRect.Location, originPhysical, scale), new Size((int)Math.Round(dipRect.Width * scale), (int)Math.Round(dipRect.Height * scale)));
}

public static class WindowHelper
{
    // ---- 自动检测（AutoDetect WindowDetector）的 macOS 实现 ----
    // Core 的 WindowDetector 先查快照（空）→ 兜底调 GetTopLevelWindowFromPoint + GetWindowBounds。
    // macOS 没有 HWND，这里用伪句柄（非零哨兵）+ 最近命中矩形缓存桥接原生 CGWindowList 查询。
    private static readonly IntPtr PseudoWindowHandle = new IntPtr(0x594E); // "YN"
    private static Rectangle _lastHitRect;

    public static Rectangle GetWindowBounds(IntPtr hwnd)
        => hwnd == PseudoWindowHandle ? _lastHitRect : Rectangle.Empty;

    public static IEnumerable<IntPtr> EnumerateVisibleTopLevelWindows() => Array.Empty<IntPtr>();

    public static IntPtr GetTopLevelWindowFromPoint(Point screenPoint) => QueryWindowAt(screenPoint);
    public static IntPtr GetTopLevelWindowFromPointIgnoringWindow(Point screenPoint, IntPtr excludedHwnd) => QueryWindowAt(screenPoint);
    public static IntPtr GetWindowFromPointIgnoringWindow(Point screenPoint, IntPtr excludedHwnd) => QueryWindowAt(screenPoint);

    private static IntPtr QueryWindowAt(Point screenPoint)
    {
        try
        {
            // screenPoint 是全局物理像素；原生接口吃全局逻辑点。
            var (px, py) = MacNative.PixelsToPoints(screenPoint.X, screenPoint.Y);
            if (MacNative.ysm_window_at_point(px, py, out double x, out double y, out double w, out double h) == 0)
                return IntPtr.Zero;
            var (x1, y1) = MacNative.PointsToPixels(x, y);
            var (x2, y2) = MacNative.PointsToPixels(x + w, y + h);
            _lastHitRect = Rectangle.FromLTRB((int)Math.Round(x1), (int)Math.Round(y1), (int)Math.Round(x2), (int)Math.Round(y2));
            return PseudoWindowHandle;
        }
        catch { return IntPtr.Zero; }
    }

    // Full-screen capture overlay must sit above the menu bar (24), status bar (25) and Dock (20)
    // so selections can start anywhere. Native popup windows (ToolTip/ContextMenu at level 101)
    // are raised above this via the native overlay popup guard in YuSnipMac.m.
    public const int TopmostWindowLevel = 2000;
    public static bool ForceTopmost(IntPtr hwnd) { if (hwnd != IntPtr.Zero) MacNative.ysm_window_set_level(hwnd, TopmostWindowLevel); return hwnd != IntPtr.Zero; }
    public static void EnforceTopmost(IntPtr hwnd) => ForceTopmost(hwnd);
    public static void StopEnforceTopmost(IntPtr hwnd) { }
    public static bool IsEnforceTopmostActive(IntPtr hwnd) => false;
    public static void MakeToolWindowNoActivate(IntPtr hwnd, bool transparent)
    {
        if (hwnd == IntPtr.Zero) return;
        MacNative.ysm_window_set_non_activating(hwnd, 1);
        MacNative.ysm_window_set_click_through(hwnd, transparent ? 1 : 0);
    }
    public static bool MakeHitTestTransparent(IntPtr hwnd) { if (hwnd == IntPtr.Zero) return false; MacNative.ysm_window_set_click_through(hwnd, 1); return true; }
    public static bool MakeSelectiveHitTestTransparent(IntPtr hwnd, Func<int, int, bool> isInteractive) => false;
    public static void ReleaseSelectiveHitTestTransparent(IntPtr hwnd) { if (hwnd != IntPtr.Zero) MacNative.ysm_window_set_click_through(hwnd, 0); }
    public static void SetWholeWindowClickThrough(IntPtr hwnd, bool enabled) { if (hwnd != IntPtr.Zero) MacNative.ysm_window_set_click_through(hwnd, enabled ? 1 : 0); }
    public static void SetWindowNoActivate(IntPtr hwnd, bool noActivate) { if (hwnd != IntPtr.Zero) MacNative.ysm_window_set_non_activating(hwnd, noActivate ? 1 : 0); }
    public static bool DisableWindowChromeEffects(IntPtr hwnd) => false;
    public static bool IsInputTransparentOverlay(IntPtr hwnd) => false;
    public static void DisableIme(IntPtr hwnd) { }
    public static bool IsWindowCloaked(IntPtr hwnd) => false;
    public static void PreventMinimize(IntPtr hwnd, Action? onMinimizeAttempt = null) { }
    public static void RemoveMinimizePrevention(IntPtr hwnd) { }
}

public static class WindowsMessages
{
    public const uint WM_QUIT = 0x0012;
    public const uint WM_USER = 0x0400;
    public const uint WM_HOTKEY = 0x0312;
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_KEYUP = 0x0101;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONDOWN = 0x0204;
    public const uint WM_RBUTTONUP = 0x0205;
}

public static class Win32Clipboard
{
    public static bool SetText(string text) => MacNative.ysm_clipboard_set_text(text) != 0;
    public static string? TryGetText() => MacNative.GetClipboardText();
    public static IntPtr SetClipboardFormats(IReadOnlyList<ClipboardFormatEntry> entries, Func<bool>? canPublish = null)
    {
        foreach (var e in entries)
        {
            if (e.Format == ClipboardFormatKind.Text && e.Text != null) return MacNative.ysm_clipboard_set_text(e.Text) != 0 ? new IntPtr(1) : IntPtr.Zero;
            if (e.Format == ClipboardFormatKind.Png && e.Data != null) return MacNative.ysm_clipboard_set_png(e.Data, e.Data.Length) != 0 ? new IntPtr(1) : IntPtr.Zero;
        }
        return IntPtr.Zero;
    }
    public static void WriteFileDrop(IReadOnlyList<string> filePaths, IntPtr owner)
    {
        if (!MacNative.SetClipboardFileDrop(filePaths))
            throw new InvalidOperationException("无法将文件写入 macOS 剪贴板");
    }
}

public enum ClipboardFormatKind { Text, Png, Html, Dib, FileDrop, Custom }
public sealed class ClipboardFormatEntry
{
    public ClipboardFormatKind Format { get; init; }
    public string? Name { get; init; }
    public string? Text { get; init; }
    public byte[]? Data { get; init; }
}
