using System;
using System.Drawing.Imaging;

namespace ScreenCaptureTool.Core.Capture
{
    /// <summary>
    /// 32bpp 位图 <c>LockBits</c> 的平台相关格式选择。
    ///
    /// Windows GDI+：按源格式锁定即零拷贝，<see cref="Format32bppRgb"/> 位图用 <see cref="PixelFormat.Format32bppRgb"/> 读锁最快。
    /// macOS libgdiplus：内部一律以 32bppARGB 存储，只有 <see cref="PixelFormat.Format32bppArgb"/> 读锁才返回内部指针；
    /// 请求 <see cref="PixelFormat.Format32bppRgb"/> 会被当成格式转换，整帧拷贝一遍（1080×780 约 5ms/次，Retina 全屏约 40ms）。
    /// 对不透明内容两种读法的 BGR 字节完全一致、A 恒为 0xFF，所以只读锁在 macOS 上统一用 Argb。
    /// 写锁仍按源格式请求，由 libgdiplus 把 alpha 归一为 0xFF，避免透明像素污染成品。
    /// </summary>
    public static class BitmapLockFormats
    {
        /// <summary>32bpp 不透明位图的只读锁定格式（RGB 三通道读取结果与源格式锁定一致）。</summary>
        public static readonly PixelFormat Read32 = OperatingSystem.IsWindows()
            ? PixelFormat.Format32bppRgb
            : PixelFormat.Format32bppArgb;

        /// <summary>把"源格式优先"的只读锁定格式映射到当前平台最快的等价格式；非 32bpp 格式原样返回。</summary>
        public static PixelFormat ForRead(PixelFormat sourceFormat)
        {
            if (sourceFormat == PixelFormat.Format32bppRgb || sourceFormat == PixelFormat.Format32bppArgb)
                return Read32;
            return sourceFormat;
        }
    }
}
