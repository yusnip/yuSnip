using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Core.Capture
{
    /// <summary>
    /// 高性能 Win32 DIBSection BitBlt 屏幕截图实现。一次性截下整虚拟屏幕（含多显示器）。
    /// 
    /// 性能升级：
    /// - 废弃缓慢的 GDI+ Graphics.CopyFromScreen（耗时 55~70ms）
    /// - 改用底层的 CreateDIBSection + BitBlt(SRCCOPY | CAPTUREBLT) + 零拷贝 Bitmap 包装（耗时 5~12ms）
    /// - 内存直接映射，极大减少内存分配与 CPU 拷贝时延
    /// </summary>
    public sealed class ScreenCapturer : IScreenCapturer
    {
        public CapturedFrame CaptureVirtualScreen() => CaptureVirtualScreen(captureCursor: true);

        public CapturedFrame CaptureVirtualScreen(bool captureCursor)
        {
            using (PerformanceTimer.Measure("ScreenCapturer.CaptureVirtualScreen"))
            {
                Rectangle virt = MonitorHelper.GetVirtualScreenRect();
                int width = virt.Width;
                int height = virt.Height;

                if (width <= 0 || height <= 0)
                {
                    throw new InvalidOperationException($"虚拟屏幕尺寸非法: {width}x{height}");
                }

                IntPtr hdcScreen = IntPtr.Zero;
                IntPtr hdcMem = IntPtr.Zero;
                IntPtr hBmp = IntPtr.Zero;
                IntPtr hOldBmp = IntPtr.Zero;
                Bitmap? bmp = null;

                try
                {
                    hdcScreen = NativeMethods.GetDC(IntPtr.Zero);
                    if (hdcScreen == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("无法获取屏幕设备上下文 (GetDC 失败)");
                    }

                    int logPixelsX = NativeMethods.GetDeviceCaps(hdcScreen, NativeMethods.LOGPIXELSX);
                    double dpiScale = logPixelsX > 0 ? logPixelsX / 96.0 : 1.0;

                    hdcMem = NativeMethods.CreateCompatibleDC(hdcScreen);
                    if (hdcMem == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("无法创建内存设备上下文 (CreateCompatibleDC 失败)");
                    }

                    var bmi = new NativeMethods.BITMAPINFO
                    {
                        bmiHeader = new NativeMethods.BITMAPINFOHEADER
                        {
                            biSize = Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                            biWidth = width,
                            biHeight = -height, // 负数表示从上到下的 DIB (Top-Down)
                            biPlanes = 1,
                            biBitCount = 32,
                            biCompression = 0, // BI_RGB
                            biSizeImage = width * height * 4
                        }
                    };

                    IntPtr pBits;
                    using (PerformanceTimer.Measure("ScreenCapturer.CreateDib"))
                        hBmp = NativeMethods.CreateDIBSection(
                            hdcMem,
                            ref bmi,
                            (uint)NativeMethods.DIB_RGB_COLORS,
                            out pBits,
                            IntPtr.Zero,
                            0);

                    if (hBmp == IntPtr.Zero || pBits == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("创建 DIBSection 失败");
                    }

                    hOldBmp = NativeMethods.SelectObject(hdcMem, hBmp);

                    // 拷贝屏幕内容：SRCCOPY | CAPTUREBLT 保证捕获半透明和分层窗口
                    int rop = NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT;
                    bool bltSuccess;
                    using (PerformanceTimer.Measure("ScreenCapturer.BitBlt"))
                        bltSuccess = NativeMethods.BitBlt(
                            hdcMem,
                            0, 0,
                            width, height,
                            hdcScreen,
                            virt.X, virt.Y,
                            rop);

                    nint cursorHandle = 0;
                    Point cursorScreenPos = default;
                    Bitmap? cursorBitmap = null;
                    Size cursorDisplaySize = default;
                    if (captureCursor)
                    {
                        CaptureCursorSnapshot(hdcScreen, out cursorHandle, out cursorScreenPos,
                            out cursorBitmap, out cursorDisplaySize);
                    }

                    if (!bltSuccess)
                    {
                        throw new InvalidOperationException("BitBlt 截屏操作失败");
                    }

                    // DIB 随后会被后台转换器直接读内存，必须在发起 BitBlt 的线程冲刷 GDI 批次。
                    // 否则首帧可能读到尚未完成写入的像素，不能靠换线程后的 LockBits 补救。
                    if (!NativeMethods.GdiFlush())
                        throw new InvalidOperationException("GDI 截屏像素同步失败");

                    // 冻结并发布前补齐 HDR 输出，未完成的输出可补采一次。
                    HdrScreenCapture.CopySnapshot(virt, pBits, checked(width * 4));

                    // 使用零拷贝 Bitmap 包装 DIBSection 内存块
                    int stride = width * 4;
                    bmp = new Bitmap(width, height, stride, PixelFormat.Format32bppRgb, pBits);

                    // 释放 DC 资源（hBmp 交由 CapturedFrame 管理释放）
                    NativeMethods.SelectObject(hdcMem, hOldBmp);
                    hOldBmp = IntPtr.Zero;
                    NativeMethods.DeleteDC(hdcMem);
                    hdcMem = IntPtr.Zero;
                    NativeMethods.ReleaseDC(IntPtr.Zero, hdcScreen);
                    hdcScreen = IntPtr.Zero;

                    IntPtr ownedHBmp = hBmp;
                    hBmp = IntPtr.Zero; // 移交所有权

                    return new CapturedFrame(bmp, virt, dpiScale, ownedHBmp, pBits,
                        cursorHandle, cursorScreenPos, cursorBitmap, cursorDisplaySize);
                }
                catch (Exception ex)
                {
                    try { bmp?.Dispose(); } catch { }
                    if (hOldBmp != IntPtr.Zero && hdcMem != IntPtr.Zero)
                    {
                        try { NativeMethods.SelectObject(hdcMem, hOldBmp); } catch { }
                    }
                    if (hBmp != IntPtr.Zero)
                    {
                        try { NativeMethods.DeleteObject(hBmp); } catch { }
                    }
                    if (hdcMem != IntPtr.Zero)
                    {
                        try { NativeMethods.DeleteDC(hdcMem); } catch { }
                    }
                    if (hdcScreen != IntPtr.Zero)
                    {
                        try { NativeMethods.ReleaseDC(IntPtr.Zero, hdcScreen); } catch { }
                    }

                    AppLogger.Error("ScreenCapturer.CaptureVirtualScreen 失败", ex);
                    throw new InvalidOperationException("屏幕截图失败：" + ex.Message, ex);
                }
            }
        }
        private static void CaptureCursorSnapshot(IntPtr hdcScreen, out nint cursorHandle, out Point cursorScreenPos,
            out Bitmap? cursorBitmap, out Size cursorDisplaySize)
        {
            cursorHandle = 0;
            cursorScreenPos = default;
            cursorBitmap = null;
            cursorDisplaySize = default;
            try
            {
                var info = new NativeMethods.RecordingCursorInfo
                {
                    Size = (uint)Marshal.SizeOf<NativeMethods.RecordingCursorInfo>(),
                };
                if (!NativeMethods.GetCursorInfo(ref info) || (info.Flags & 1) == 0 || info.Cursor == 0) return;

                if (!NativeMethods.GetIconInfo(info.Cursor, out var iconInfo)) return;
                try
                {
                    int hotX = (int)iconInfo.HotspotX;
                    int hotY = (int)iconInfo.HotspotY;

                    uint primaryDpi = GetPrimaryDpi();
                    uint cursorDpi = GetMonitorDpiAt(info.X, info.Y, primaryDpi);
                    int cursorBaseSize = ReadWindowsCursorBaseSize();
                    int primarySmCx = GetCursorMetricForDpi(primaryDpi);
                    int cursorSmCx = GetCursorMetricForDpi(cursorDpi);
                    int expectedPx = cursorBaseSize > 32
                        ? Math.Max(16, (int)Math.Round(cursorBaseSize * (cursorDpi / 96.0)))
                        : cursorSmCx;

                    if (iconInfo.Color != 0 && NativeMethods.GetBitmapObject(iconInfo.Color, Marshal.SizeOf<NativeMethods.GdiBitmap>(), out var colorBm) > 0
                        && colorBm.Width > 0 && colorBm.Height > 0)
                    {
                        int nativeW = colorBm.Width;
                        int nativeH = Math.Abs(colorBm.Height);
                        Bitmap? nativeBmp = ExtractColorCursorBitmap(hdcScreen, iconInfo.Color, iconInfo.Mask, nativeW, nativeH);
                        if (nativeBmp != null)
                        {
                            (int targetW, int targetH) = ResolveCursorDisplaySize(
                                nativeW, nativeH, expectedPx, primarySmCx, cursorBaseSize, primaryDpi, cursorDpi);

                            if (HighDpiCursorLoader.TryLoadHighDpiCursor(
                                info.Cursor, nativeBmp, targetW, targetH,
                                out Bitmap? hdBmp, out int hdHotX, out int hdHotY) && hdBmp != null)
                            {
                                nativeBmp.Dispose();
                                cursorBitmap = hdBmp;
                                cursorDisplaySize = new Size(targetW, targetH);
                                cursorScreenPos = new Point(info.X - hdHotX, info.Y - hdHotY);
                                return;
                            }

                            int scaledHotX = (int)Math.Round(hotX * (double)targetW / nativeW);
                            int scaledHotY = (int)Math.Round(hotY * (double)targetH / nativeH);

                            if (targetW != nativeW || targetH != nativeH)
                            {
                                cursorBitmap = ResampleCursorHighQuality(nativeBmp, targetW, targetH);
                                nativeBmp.Dispose();
                            }
                            else
                            {
                                cursorBitmap = nativeBmp;
                            }

                            cursorDisplaySize = new Size(targetW, targetH);
                            cursorScreenPos = new Point(info.X - scaledHotX, info.Y - scaledHotY);
                            return;
                        }
                    }

                    // 黑白 XOR 光标（如 I-Beam 文本输入光标）：保留句柄以便按真实 XOR 方式绘制，并按屏幕真实尺寸缩放
                    int monoW = expectedPx;
                    int monoH = expectedPx;
                    int scaledMonoHotX = hotX;
                    int scaledMonoHotY = hotY;
                    if (iconInfo.Mask != 0 && NativeMethods.GetBitmapObject(iconInfo.Mask, Marshal.SizeOf<NativeMethods.GdiBitmap>(), out var maskBm) > 0
                        && maskBm.Width > 0 && Math.Abs(maskBm.Height) >= 2)
                    {
                        int nativeW = maskBm.Width;
                        int nativeH = Math.Abs(maskBm.Height) / 2;
                        (monoW, monoH) = ResolveCursorDisplaySize(
                            nativeW, nativeH, expectedPx, primarySmCx, cursorBaseSize, primaryDpi, cursorDpi);
                        scaledMonoHotX = (int)Math.Round(hotX * (double)monoW / nativeW);
                        scaledMonoHotY = (int)Math.Round(hotY * (double)monoH / nativeH);
                    }

                    nint cloned = NativeMethods.CopyIcon(info.Cursor);
                    if (cloned == 0) return;

                    cursorHandle = cloned;
                    cursorDisplaySize = new Size(monoW, monoH);
                    cursorScreenPos = new Point(info.X - scaledMonoHotX, info.Y - scaledMonoHotY);
                }
                finally
                {
                    if (iconInfo.Mask != 0) NativeMethods.DeleteObject(iconInfo.Mask);
                    if (iconInfo.Color != 0) NativeMethods.DeleteObject(iconInfo.Color);
                }
            }
            catch
            {
                try { cursorBitmap?.Dispose(); } catch { }
                cursorBitmap = null;
                if (cursorHandle != 0)
                {
                    try { NativeMethods.DestroyIcon(cursorHandle); } catch { }
                    cursorHandle = 0;
                }
            }
        }

        private static (int W, int H) ResolveCursorDisplaySize(
            int nativeW, int nativeH, int expectedPx, int primarySmCx, int cursorBaseSize, uint primaryDpi, uint cursorDpi)
        {
            if (nativeW <= 0 || nativeH <= 0 || expectedPx < 16) return (nativeW, nativeH);

            // 非方形自定义光标（如绘图工具特制光标）保持原始像素尺寸
            if (nativeW != nativeH) return (nativeW, nativeH);

            // 1) 用户在 Windows「辅助功能 → 鼠标指针大小」放大了指针（CursorBaseSize > 32）
            if (cursorBaseSize > 32 && nativeW != expectedPx)
                return (expectedPx, expectedPx);

            // 2) 多屏混 DPI：光标位于与主屏 DPI 不同的副屏，系统按副屏 DPI 缩放显示
            if (cursorDpi != primaryDpi && Math.Abs(nativeW - primarySmCx) <= 2 && nativeW != expectedPx)
                return (expectedPx, expectedPx);

            // 3) 高分屏上仅含 32×32 帧的单尺寸美化指针：Windows DWM 会按 SM_CXCURSOR 放大显示
            if (nativeW == 32 && expectedPx > 32)
                return (expectedPx, expectedPx);

            return (nativeW, nativeH);
        }

        private static Bitmap? ExtractColorCursorBitmap(IntPtr hdc, nint hbmColor, nint hbmMask, int width, int height)
        {
            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-Down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                }
            };

            byte[] colorBits = new byte[width * height * 4];
            if (NativeMethods.GetDIBits(hdc, hbmColor, 0, (uint)height, colorBits, ref bmi, (uint)NativeMethods.DIB_RGB_COLORS) == 0)
                return null;

            bool hasAlpha = false;
            for (int i = 3; i < colorBits.Length; i += 4)
            {
                if (colorBits[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            // 传统 24bpp 彩色光标没有 Alpha 通道：用 hbmMask 的 1-bit 透明掩码补回不透明度
            if (!hasAlpha && hbmMask != 0)
            {
                byte[] maskBits = new byte[width * height * 4];
                if (NativeMethods.GetDIBits(hdc, hbmMask, 0, (uint)height, maskBits, ref bmi, (uint)NativeMethods.DIB_RGB_COLORS) != 0)
                {
                    for (int i = 0; i < colorBits.Length; i += 4)
                    {
                        bool transparent = maskBits[i] > 127;
                        colorBits[i + 3] = transparent ? (byte)0 : (byte)255;
                    }
                }
            }

            // 预乘 Alpha 后再写入 Format32bppPArgb，防止缩放和合成时透明像素 RGB 渗边形成黑边或锯齿。
            HighDpiCursorLoader.PremultiplyBgraInPlace(colorBits);

            var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = width * 4;
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(colorBits, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        internal static Bitmap ResampleCursorHighQuality(Bitmap source, int targetW, int targetH)
        {
            var dst = new Bitmap(targetW, targetH, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(dst);
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            using var attrs = new ImageAttributes();
            attrs.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
            g.DrawImage(source, new Rectangle(0, 0, targetW, targetH), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attrs);
            return dst;
        }

        private static uint GetPrimaryDpi()
        {
            try
            {
                uint dpi = NativeMethods.GetDpiForSystem();
                return dpi >= 96 ? dpi : 96;
            }
            catch { return 96; }
        }

        private static uint GetMonitorDpiAt(int x, int y, uint fallbackDpi)
        {
            try
            {
                nint hMon = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = x, Y = y }, NativeMethods.MONITOR_DEFAULTTONEAREST);
                if (hMon != 0 && NativeMethods.GetDpiForMonitor(hMon, NativeMethods.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx >= 96)
                    return dx;
            }
            catch { }
            return fallbackDpi;
        }

        private static int GetCursorMetricForDpi(uint dpi)
        {
            try
            {
                int px = NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXCURSOR, dpi);
                if (px >= 16) return px;
            }
            catch { }
            int fallback = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXCURSOR);
            return fallback >= 16 ? fallback : (int)Math.Round(32.0 * dpi / 96.0);
        }

        private static int ReadWindowsCursorBaseSize()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
                object? val = key?.GetValue("CursorBaseSize");
                if (val is int i && i >= 16 && i <= 256) return i;
            }
            catch { }
            return 32;
        }
    }
}
