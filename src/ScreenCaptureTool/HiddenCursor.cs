using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ScreenCaptureTool;

/// <summary>
/// "隐藏系统光标、改用自绘指针"的统一入口（画笔/橡皮/贴图标注/趋势图悬停共用）。
///
/// Windows：<see cref="StandardCursorType.None"/> 即真正隐藏光标。
/// macOS：Avalonia.Native 把 None 实现为 <c>[NSCursor hide]</c>——这是**应用级**的隐藏计数，只有在同一 TopLevel
/// 里再把光标切回可见类型时才会 <c>unhide</c>；指针从控件直接移出窗口、或落入 ToolTip 弹出层等路径不会触发切换，
/// 计数就留在了隐藏态，整个 App 的鼠标箭头从此消失（2026-12-31 实报：设置页趋势图 hover 后光标不恢复）。
/// 因此 macOS 改用一张全透明的自定义光标：视觉效果同样是"看不见系统光标"，但不碰全局隐藏计数。
/// </summary>
internal static class HiddenCursor
{
    private static Cursor? _instance;

    /// <summary>调用方按引用比较（"当前是否处于隐藏光标态"），所以必须是同一实例。须在 UI 线程取用。</summary>
    public static Cursor Instance => _instance ??= Create();

    private static Cursor Create()
    {
        if (!OperatingSystem.IsMacOS())
            return new Cursor(StandardCursorType.None);
        var size = new PixelSize(2, 2);
        var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var buffer = bitmap.Lock())
        {
            unsafe
            {
                for (int y = 0; y < size.Height; y++)
                    new Span<byte>((void*)IntPtr.Add(buffer.Address, y * buffer.RowBytes), Math.Min(buffer.RowBytes, size.Width * 4)).Clear();
            }
        }
        return new Cursor(bitmap, new PixelPoint(0, 0));
    }
}
