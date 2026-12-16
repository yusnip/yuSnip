using System;
using System.Drawing;

namespace ScreenCaptureTool.Core.Capture
{
    /// <summary>
    /// 一次"冻结整屏"截图的产物。<see cref="FullScreen"/> 为整虚拟屏幕的物理像素位图，
    /// <see cref="VirtualScreenRect"/> 是该位图在系统坐标系中的位置（多屏时左上角可能为负）。
    ///
    /// 实现 <see cref="IDisposable"/>，因为持有 <see cref="Bitmap"/> 资源（非托管 GDI+ 句柄）。
    /// 调用方有义务在使用完毕后 Dispose。
    /// </summary>
    public sealed class CapturedFrame : IDisposable
    {
        /// <summary>整虚拟屏幕的位图，物理像素。所有权归本对象，Dispose 时一并释放。</summary>
        public Bitmap FullScreen { get; }

        /// <summary>该位图在屏幕坐标系中的矩形（物理像素）。</summary>
        public Rectangle VirtualScreenRect { get; }

        /// <summary>截屏时的主显示器 DPI 缩放（96 DPI = 1.0）。多显示器各自缩放时此值为参考值。</summary>
        public double DpiScale { get; }

        /// <summary>截屏时机的高精度时间戳，便于性能分析与日志。</summary>
        public DateTime CapturedAt { get; }

        /// <summary>截屏时捕获到的鼠标光标句柄（仅用于黑白 XOR 光标回退绘制，由本对象持有并在 Dispose 时销毁）。</summary>
        public IntPtr CursorHandle { get; }

        /// <summary>无损提取并按屏幕真实物理尺寸对齐后的 32bpp ARGB 光标位图（预览与最终出图共用，避免糊边与尺寸偏差）。</summary>
        public Bitmap? CursorBitmap { get; }

        /// <summary>截屏时鼠标光标左上角在屏幕物理坐标系中的位置（已按最终显示尺寸扣除热点偏移）。</summary>
        public Point CursorScreenPos { get; }

        /// <summary>光标在屏幕上的真实物理像素显示尺寸（用于 XOR 回退绘制时保持一致尺寸）。</summary>
        public Size CursorDisplaySize { get; }

        public bool HasCursor => !_disposed && (CursorBitmap != null || CursorHandle != IntPtr.Zero);

        private readonly IntPtr _hBitmap;
        private readonly IntPtr _opaqueDibPixels;
        private readonly int _opaqueDibStride;
        private bool _disposed;

        public CapturedFrame(Bitmap fullScreen, Rectangle virtualScreenRect, double dpiScale, IntPtr hBitmap = default,
            IntPtr opaqueDibPixels = default, IntPtr cursorHandle = default, Point cursorScreenPos = default,
            Bitmap? cursorBitmap = null, Size cursorDisplaySize = default)
        {
            FullScreen = fullScreen ?? throw new ArgumentNullException(nameof(fullScreen));
            VirtualScreenRect = virtualScreenRect;
            DpiScale = dpiScale > 0 ? dpiScale : 1.0;
            CapturedAt = DateTime.UtcNow;
            _hBitmap = hBitmap;
            CursorHandle = cursorHandle;
            CursorBitmap = cursorBitmap;
            CursorScreenPos = cursorScreenPos;
            CursorDisplaySize = cursorDisplaySize;
            // 仅 ScreenCapturer 的自有、正步长、32 位不透明 DIB 可以走此通路。
            if (hBitmap != IntPtr.Zero && opaqueDibPixels != IntPtr.Zero &&
                FullScreen.PixelFormat == System.Drawing.Imaging.PixelFormat.Format32bppRgb)
            {
                _opaqueDibPixels = opaqueDibPixels;
                _opaqueDibStride = checked(FullScreen.Width * 4);
            }
        }

        public bool HasOpaqueDib => !_disposed && _opaqueDibPixels != IntPtr.Zero;

        /// <summary>
        /// 在帧所有权内复制原生不透明像素；不暴露可在 Dispose 后使用的源指针。
        /// 调用方须保证本帧尚未释放，且目标 framebuffer 在整个复制期间已锁定。
        /// </summary>
        public unsafe bool TryCopyOpaqueDibTo(IntPtr destination, int destinationStride, int destinationRows)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_opaqueDibPixels == IntPtr.Zero) return false;
            if (destination == IntPtr.Zero || destinationStride < _opaqueDibStride || destinationRows < FullScreen.Height)
                throw new ArgumentException("目标缓冲区不足以容纳截图像素");
            if (destinationStride == _opaqueDibStride)
            {
                long bytes = (long)_opaqueDibStride * FullScreen.Height;
                Buffer.MemoryCopy((void*)_opaqueDibPixels, (void*)destination, bytes, bytes);
            }
            else
            {
                for (int y = 0; y < FullScreen.Height; y++)
                    Buffer.MemoryCopy((byte*)_opaqueDibPixels + (long)y * _opaqueDibStride,
                        (byte*)destination + (long)y * destinationStride, destinationStride, _opaqueDibStride);
            }
            return true;
        }

        /// <summary>将截屏瞬间捕获的光标绘制到目标裁剪位图上（按目标位图对应的屏幕矩形偏移）。</summary>
        public void DrawCursor(Bitmap target, Rectangle targetScreenRect)
        {
            if (_disposed || target == null) return;
            int dx = CursorScreenPos.X - targetScreenRect.X;
            int dy = CursorScreenPos.Y - targetScreenRect.Y;

            // 优先使用无损提取的 32bpp ARGB 位图：保留完整平滑抗锯齿与阴影透明通道，
            // 且与遮罩层预览 100% 像素一致，彻底避免 GDI DrawIconEx 的糊边、错尺寸与 Alpha 穿孔。
            if (CursorBitmap != null)
            {
                using var g = Graphics.FromImage(target);
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(CursorBitmap, dx, dy, CursorBitmap.Width, CursorBitmap.Height);
                return;
            }

            if (CursorHandle == IntPtr.Zero) return;
            using (var g = Graphics.FromImage(target))
            {
                IntPtr hdc = g.GetHdc();
                try
                {
                    int w = CursorDisplaySize.Width > 0 ? CursorDisplaySize.Width : 0;
                    int h = CursorDisplaySize.Height > 0 ? CursorDisplaySize.Height : 0;
                    ScreenCaptureTool.Platform.NativeMethods.DrawIconEx(
                        hdc, dx, dy, CursorHandle, w, h, 0, 0, 3);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }
        }

        /// <summary>生成用于遮罩层实时预览的光标位图副本（调用方负责释放）。</summary>
        public Bitmap? CreateCursorPreviewBitmap()
        {
            if (_disposed) return null;
            if (CursorBitmap != null)
            {
                try { return (Bitmap)CursorBitmap.Clone(); }
                catch { }
            }
            if (CursorHandle == IntPtr.Zero) return null;
            try
            {
                using var icon = Icon.FromHandle(CursorHandle);
                return icon.ToBitmap();
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { FullScreen.Dispose(); } catch { /* 资源释放不向上抛 */ }
            try { CursorBitmap?.Dispose(); } catch { }
            if (CursorHandle != IntPtr.Zero)
            {
                try { ScreenCaptureTool.Platform.NativeMethods.DestroyIcon(CursorHandle); } catch { }
            }
            if (_hBitmap != IntPtr.Zero)
            {
                try { ScreenCaptureTool.Platform.NativeMethods.DeleteObject(_hBitmap); } catch { }
            }
        }
    }
}
