using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace ScreenCaptureTool;

/// <summary>
/// Platform seam for DPI scaling and window-position units.
/// Windows: Avalonia positions windows and measures desktop scaling in physical pixels.
/// macOS: Avalonia window positions/scaling are expressed in points (1x), while the screen
/// capture pipeline works in backing pixels (points × backingScaleFactor). These helpers keep
/// the shared Windows-era geometry code correct on both platforms.
/// </summary>
internal static class MacAware
{
    public static double EffectiveScaling(Window window)
    {
#if MACOS
        double s = window.RenderScaling;
        return s > 0 ? s : 1.0;
#else
        return window.DesktopScaling;
#endif
    }

    public static PixelPoint ToWindowPosition(int physicalX, int physicalY)
    {
#if MACOS
        var (x, y) = ScreenCaptureTool.Platform.MacNative.PixelsToPoints(physicalX, physicalY);
        return new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
#else
        return new PixelPoint(physicalX, physicalY);
#endif
    }

    public static PixelPoint ToWindowPosition(PixelPoint physical) => ToWindowPosition(physical.X, physical.Y);

    public static PixelPoint PhysicalPosition(Window window) => ToPhysicalPosition(window.Position);

    public static PixelPoint ToPhysicalPosition(PixelPoint windowPosition)
    {
#if MACOS
        var (x, y) = ScreenCaptureTool.Platform.MacNative.PointsToPixels(windowPosition.X, windowPosition.Y);
        return new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
#else
        return windowPosition;
#endif
    }

    // ── Avalonia Screen 几何 ─────────────────────────────────────────────
    //
    // Avalonia 的 Screen.Bounds / Screen.WorkingArea / Screen.Scaling 是"平台像素"口径：
    //   Windows：物理像素 + 真实 DPI 缩放（1.25 / 1.5 / 2 …）；
    //   macOS：逻辑点，且 Scaling 恒为 1（实测 11.2.8：Bounds=1728×1117、Scaling=1，而窗口 RenderScaling=2）。
    // Windows 时代的窗口定位代码一律按"物理像素 + 真实缩放"使用这些值，直接照搬到 Retina 上就是
    // 把工作区当半屏大、再被 ToWindowPosition 折半一次——通知/浮窗全跑到左上角。以下入口在 macOS 上换算，Windows 上原样返回。

    /// <summary>Avalonia Screen 口径的矩形（macOS 为逻辑点）→ 物理像素。</summary>
    public static PixelRect ScreenRectToPhysical(PixelRect rect)
    {
#if MACOS
        if (rect.Width <= 0 || rect.Height <= 0) return rect;
        var (x, y) = ScreenCaptureTool.Platform.MacNative.PointsToPixels(rect.X, rect.Y);
        double s = ScreenCaptureTool.Platform.MacNative.ScaleAtPoint(
            rect.X + rect.Width / 2.0, rect.Y + rect.Height / 2.0);
        if (s <= 0) s = 1.0;
        return new PixelRect((int)Math.Round(x), (int)Math.Round(y),
            (int)Math.Round(rect.Width * s), (int)Math.Round(rect.Height * s));
#else
        return rect;
#endif
    }

    /// <summary>屏幕工作区（物理像素）。</summary>
    public static PixelRect WorkingAreaPx(Avalonia.Platform.Screen screen) => ScreenRectToPhysical(screen.WorkingArea);

    /// <summary>屏幕完整范围（物理像素）。</summary>
    public static PixelRect ScreenBoundsPx(Avalonia.Platform.Screen screen) => ScreenRectToPhysical(screen.Bounds);

    /// <summary>
    /// 该屏的 DPI 缩放（物理像素 / DIP）。macOS 上 <see cref="Avalonia.Platform.Screen.Scaling"/> 恒为 1 不能用，
    /// 改取该屏中心点所在显示器的 backingScaleFactor；Windows 上沿用 <see cref="Avalonia.Platform.Screen.Scaling"/>。
    /// </summary>
    public static double ScreenScaling(Avalonia.Platform.Screen? screen, double fallback)
    {
#if MACOS
        if (screen != null)
        {
            double s = ScreenCaptureTool.Platform.MacNative.ScaleAtPoint(
                screen.WorkingArea.X + screen.WorkingArea.Width / 2.0,
                screen.WorkingArea.Y + screen.WorkingArea.Height / 2.0);
            if (s > 0) return s;
        }
        return fallback > 0 ? fallback : 1.0;
#else
        return screen != null && screen.Scaling > 0 ? screen.Scaling : (fallback > 0 ? fallback : 1.0);
#endif
    }

    /// <summary>屏幕工作区尺寸（DIP），给"布局上限 / 居中"用。Windows＝物理像素 ÷ 缩放；macOS＝逻辑点本身。</summary>
    public static (double Width, double Height) WorkingAreaDip(Avalonia.Platform.Screen screen)
    {
        var wa = WorkingAreaPx(screen);
        double s = ScreenScaling(screen, 1.0);
        return s > 0 ? (wa.Width / s, wa.Height / s) : (wa.Width, wa.Height);
    }

    /// <summary>用<b>物理像素</b>坐标（GetCursorPos / MonitorHelper 口径）找屏幕。</summary>
    public static Avalonia.Platform.Screen? ScreenFromPhysicalPoint(Window window, PixelPoint physical)
    {
#if MACOS
        return window.Screens.ScreenFromPoint(ToWindowPosition(physical));
#else
        return window.Screens.ScreenFromPoint(physical);
#endif
    }

    /// <summary>
    /// 控件本地 DIP → 屏幕<b>物理像素</b>。<see cref="Visual.PointToScreen"/> 在 Windows 上返回物理像素，
    /// macOS 上返回逻辑点（实测 11.2.8），与 GetCursorPos / MonitorHelper 口径对齐须在 macOS 上换算。
    /// </summary>
    public static PixelPoint PointToScreenPx(Visual visual, Point point)
    {
#if MACOS
        return ToPhysicalPosition(visual.PointToScreen(point));
#else
        return visual.PointToScreen(point);
#endif
    }

    /// <summary>屏幕<b>物理像素</b> → 控件本地 DIP（<see cref="PointToScreenPx"/> 的逆）。</summary>
    public static Point PointToClientPx(Visual visual, PixelPoint physical)
    {
#if MACOS
        return visual.PointToClient(ToWindowPosition(physical));
#else
        return visual.PointToClient(physical);
#endif
    }

    /// <summary>平台主修饰键：macOS＝Command（⌘），Windows＝Ctrl。Windows 惯例的 Ctrl 命令在 macOS 上走这里。</summary>
    public static KeyModifiers PrimaryModifier
    {
        get
        {
#if MACOS
            return KeyModifiers.Meta;
#else
            return KeyModifiers.Control;
#endif
        }
    }

    public static bool IsPrimaryModifier(KeyModifiers modifiers) => (modifiers & PrimaryModifier) != 0;

    /// <summary>主修饰键的左右按键名（macOS：⌘ 对应 LWin/RWin；Windows：Ctrl 对应 LeftCtrl/RightCtrl）。</summary>
    public static bool IsPrimaryModifierKey(Key key)
    {
#if MACOS
        return key is Key.LWin or Key.RWin;
#else
        return key is Key.LeftCtrl or Key.RightCtrl;
#endif
    }

    /// <summary>可见快捷键文案里的主修饰键（macOS 用 ⌘ 符号，Windows 用 Ctrl）。</summary>
    public static string PrimaryKeyLabel
    {
        get
        {
#if MACOS
            return "⌘";
#else
            return "Ctrl";
#endif
        }
    }

    /// <summary>可见快捷键文案里“主修饰键 + 键”的前缀（macOS：⌘；Windows：Ctrl+）。</summary>
    public static string PrimaryShortcutPrefix
    {
        get
        {
#if MACOS
            return "⌘";
#else
            return "Ctrl+";
#endif
        }
    }

    /// <summary>可见文案里的 Alt 键名（macOS 显示 Option 图标 ⌥，Windows 用 Alt）。</summary>
    public static string AltKeyLabel
    {
        get
        {
#if MACOS
            return "⌥";
#else
            return "Alt";
#endif
        }
    }

    /// <summary>
    /// Win32 风格修饰位（动作热键存储口径：1=Alt、2=Control、4=Shift、8=Win）→ Avalonia KeyModifiers。
    /// macOS 上 2 表示 ⌘（Meta）、8 表示 ⌃（Control），与 HotKeyManager 的 Carbon 映射一致。
    /// </summary>
    public static KeyModifiers FromWin32Modifiers(uint modifiers)
    {
        KeyModifiers result = KeyModifiers.None;
        if ((modifiers & 1) != 0) result |= KeyModifiers.Alt;
        if ((modifiers & 4) != 0) result |= KeyModifiers.Shift;
#if MACOS
        if ((modifiers & 2) != 0) result |= KeyModifiers.Meta;
        if ((modifiers & 8) != 0) result |= KeyModifiers.Control;
#else
        if ((modifiers & 2) != 0) result |= KeyModifiers.Control;
        if ((modifiers & 8) != 0) result |= KeyModifiers.Meta;
#endif
        return result;
    }
}
