using System;
using System.Drawing;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Platform;
using ScreenCaptureTool.Services;
using SkiaSharp;

namespace ScreenCaptureTool.Windows;

/// <summary>
/// 全局鼠标拖框期间的极轻量 Win32 分层选框预览层（UI 线程专用）。
/// <para>
/// 作用：在后台抓屏（~110–170ms）以及快速连续截图（提前松手走无窗直出）期间，
/// 立刻跟手画出用户当前正在拉动的选框边框；窗口带 <c>WDA_EXCLUDEFROMCAPTURE</c>
/// 不会被 GDI / DXGI 截屏拍入图片，也不抢焦点、不拦截鼠标。
/// 待正式 <see cref="CaptureWindow"/> 解除隐匿露面时无缝接管，背景遮罩保持原有的缓慢渐黑动画。
/// </para>
/// </summary>
internal sealed class QuickSelectionPreviewOverlay : IDisposable
{
    private const string ClassName = "yuSnip_QuickSelectionPreviewOverlay";
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const int HTTRANSPARENT = -1;
    private const int MA_NOACTIVATE = 3;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNA = 8;
    private const long IdleDibTrimThresholdPx = 1280L * 800L;

    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private static readonly NativeMethods.WndProcDelegate WndProcKeepAlive = OverlayWndProc;

    private IntPtr _hwnd;
    private bool _unsupported;
    private bool _shown;
    private bool _disposed;

    private IntPtr _hdcMem;
    private IntPtr _hBitmap;
    private IntPtr _hOldBitmap;
    private IntPtr _bits;
    private int _capW;
    private int _capH;

    private MouseActionGesture? _gesture;
    private DispatcherTimer? _timer;
    private Rectangle _lastRect;
    private double _lastScale;

    // 外观参数快照（Begin 时从设置读取，保持与 SelectionVisuals 一致）
    private bool _dashed;
    private SKColor _color = SKColors.White;
    private int _thickness = AppSettings.DefaultSelectionBorderThickness;
    private int _cornerRadiusPx;

    public void Begin(MouseActionGesture gesture, AppSettings settings)
    {
        if (_disposed || _unsupported) return;

        int thickness = AppSettings.NormalizeSelectionBorderThickness(settings.SelectionBorderThickness);
        if (thickness <= 0)
        {
            HideAll();
            return;
        }

        _gesture = gesture;
        _thickness = thickness;
        _dashed = !string.Equals(settings.SelectionBorderStyle, AppSettings.SelectionBorderStyleSolid, StringComparison.OrdinalIgnoreCase);

        int argb = settings.SelectionBorderColorArgb;
        byte a = (byte)((argb >> 24) & 0xFF);
        if (a == 0) a = 0xFF;
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        _color = new SKColor(r, g, b, a);
        _cornerRadiusPx = Math.Max(0, settings.CaptureCornerRadius);

        _lastRect = Rectangle.Empty;
        _lastScale = 0;

        if (!EnsureWindow()) return;

        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Render, OnTick);
        if (!_timer.IsEnabled) _timer.Start();

        // 同步刷新一次：如果鼠标已经拖过阈值，立刻首帧出框。
        UpdateFrame();
    }

    /// <summary>仅当当前跟踪的手势与 <paramref name="gesture"/> 相同时才结束预览，防止旧会话误关新拖框。</summary>
    public void End(MouseActionGesture? gesture)
    {
        if (gesture != null && !ReferenceEquals(_gesture, gesture)) return;
        HideAll();
    }

    public void HideAll()
    {
        _timer?.Stop();
        _gesture = null;
        _lastRect = Rectangle.Empty;
        _lastScale = 0;
        HideWindow();
    }

    private void OnTick(object? sender, EventArgs e) => UpdateFrame();

    private void UpdateFrame()
    {
        if (_disposed || _unsupported || _hwnd == IntPtr.Zero || _gesture is not { } gesture)
        {
            HideAll();
            return;
        }

        var state = gesture.Read();
        if (state.Cancelled || state.Released)
        {
            HideAll();
            return;
        }

        if (!state.Moved) return;

        int left = Math.Min(gesture.Start.X, state.Position.X);
        int top = Math.Min(gesture.Start.Y, state.Position.Y);
        int right = Math.Max(gesture.Start.X, state.Position.X);
        int bottom = Math.Max(gesture.Start.Y, state.Position.Y);
        if (right <= left || bottom <= top) return;

        var rect = new Rectangle(left, top, right - left, bottom - top);
        double scale = DpiHelper.GetScaleForPoint(left + rect.Width / 2, top + rect.Height / 2);
        if (scale <= 0) scale = 1.0;

        if (_shown && rect == _lastRect && Math.Abs(scale - _lastScale) < 0.001) return;

        if (RenderAndCommit(rect, scale))
        {
            _lastRect = rect;
            _lastScale = scale;
        }
    }

    private bool RenderAndCommit(Rectangle rect, double scale)
    {
        float strokePx = Math.Max(1f, (float)(_thickness * scale));
        int pad = (int)Math.Ceiling(strokePx) + 2;
        int winW = rect.Width + pad * 2;
        int winH = rect.Height + pad * 2;
        if (winW <= 0 || winH <= 0) return false;

        if (!EnsureDib(winW, winH)) return false;

        var info = new SKImageInfo(_capW, _capH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var surface = SKSurface.Create(info, _bits, _capW * 4))
        {
            if (surface == null) return false;
            var canvas = surface.Canvas;
            canvas.Save();
            canvas.ClipRect(SKRect.Create(0, 0, winW, winH));
            canvas.Clear(SKColors.Transparent);

            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                IsAntialias = true,
                Color = _color,
                StrokeWidth = strokePx,
            };
            if (_dashed)
            {
                float dashPx = Math.Max(2f, (float)(SelectionVisuals.BorderDashPx * scale));
                float gapPx = Math.Max(1f, (float)(SelectionVisuals.BorderGapPx * scale));
                paint.PathEffect = SKPathEffect.CreateDash([dashPx, gapPx], 0f);
            }

            float drawX = pad + 0.5f;
            float drawY = pad + 0.5f;
            float drawW = Math.Max(1f, rect.Width - 1f);
            float drawH = Math.Max(1f, rect.Height - 1f);
            var skRect = SKRect.Create(drawX, drawY, drawW, drawH);

            float radius = Math.Min(_cornerRadiusPx, Math.Min(drawW, drawH) / 2f);
            if (radius > 0.5f)
                canvas.DrawRoundRect(skRect, radius, radius, paint);
            else
                canvas.DrawRect(skRect, paint);

            canvas.Restore();
            surface.Flush();
        }

        var dst = new NativeMethods.POINT { X = rect.Left - pad, Y = rect.Top - pad };
        var sz = new NativeMethods.SIZE { cx = winW, cy = winH };
        var src = new NativeMethods.POINT { X = 0, Y = 0 };
        var blend = new NativeMethods.BLENDFUNCTION
        {
            BlendOp = NativeMethods.AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = NativeMethods.AC_SRC_ALPHA,
        };

        bool ok = NativeMethods.UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref dst, ref sz, _hdcMem, ref src,
            0, ref blend, NativeMethods.ULW_ALPHA);
        if (!ok)
        {
            AppLogger.Warn("QuickSelectionPreviewOverlay: UpdateLayeredWindow 失败 err=" + Marshal.GetLastWin32Error());
            return false;
        }

        if (!_shown)
        {
            NativeMethods.ShowWindow(_hwnd, SW_SHOWNA);
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            _shown = true;
        }
        return true;
    }

    private void HideWindow()
    {
        if (_shown && _hwnd != IntPtr.Zero)
        {
            NativeMethods.ShowWindow(_hwnd, SW_HIDE);
            _shown = false;
        }
        if ((long)_capW * _capH > IdleDibTrimThresholdPx)
            FreeDib();
    }

    private bool EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return true;
        if (_unsupported) return false;

        try
        {
            EnsureClass();
            uint ex = (uint)(NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
                             NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW |
                             NativeMethods.WS_EX_TOPMOST);
            IntPtr hwnd = NativeMethods.CreateWindowExW(ex, ClassName, null, NativeMethods.WS_POPUP,
                0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, NativeMethods.GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                AppLogger.Warn("QuickSelectionPreviewOverlay: CreateWindowExW 失败 err=" + Marshal.GetLastWin32Error());
                _unsupported = true;
                return false;
            }

            // 必须排除截屏：防止预览框被 GDI/DXGI 抓进冻结背景图或最终截图里。
            if (!NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE))
            {
                int err = Marshal.GetLastWin32Error();
                AppLogger.Warn("QuickSelectionPreviewOverlay: SetWindowDisplayAffinity 不可用，自动禁用前置预览框 err=" + err);
                NativeMethods.DestroyWindow(hwnd);
                _unsupported = true;
                return false;
            }

            _hwnd = hwnd;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("QuickSelectionPreviewOverlay: 初始化失败，自动禁用前置预览框：" + ex.Message);
            _unsupported = true;
            return false;
        }
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        lock (ClassLock)
        {
            if (_classRegistered) return;
            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcKeepAlive),
                hInstance = NativeMethods.GetModuleHandle(null),
                lpszClassName = ClassName,
            };
            NativeMethods.RegisterClassExW(ref wc);
            _classRegistered = true;
        }
    }

    private static IntPtr OverlayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_NCHITTEST) return (IntPtr)HTTRANSPARENT;
        if (msg == WM_MOUSEACTIVATE) return (IntPtr)MA_NOACTIVATE;
        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private bool EnsureDib(int w, int h)
    {
        if (_bits != IntPtr.Zero && w <= _capW && h <= _capH) return true;

        FreeDib();
        int cw = Math.Max(w, (int)(w * 1.25));
        int ch = Math.Max(h, (int)(h * 1.25));
        var bi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = cw,
                biHeight = -ch, // 顶向 32bpp 预乘 BGRA，与 Skia 行序一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            },
        };
        _hdcMem = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        _hBitmap = NativeMethods.CreateDIBSection(IntPtr.Zero, ref bi, (uint)NativeMethods.DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_hdcMem == IntPtr.Zero || _hBitmap == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            AppLogger.Warn($"QuickSelectionPreviewOverlay: DIB 分配失败 {cw}x{ch}");
            FreeDib();
            return false;
        }
        _hOldBitmap = NativeMethods.SelectObject(_hdcMem, _hBitmap);
        _capW = cw;
        _capH = ch;
        return true;
    }

    private void FreeDib()
    {
        if (_hdcMem != IntPtr.Zero && _hOldBitmap != IntPtr.Zero) NativeMethods.SelectObject(_hdcMem, _hOldBitmap);
        if (_hBitmap != IntPtr.Zero) NativeMethods.DeleteObject(_hBitmap);
        if (_hdcMem != IntPtr.Zero) NativeMethods.DeleteDC(_hdcMem);
        _hdcMem = _hBitmap = _hOldBitmap = _bits = IntPtr.Zero;
        _capW = _capH = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        _timer = null;
        _gesture = null;
        _shown = false;
        FreeDib();
        try
        {
            if (_hwnd != IntPtr.Zero) NativeMethods.DestroyWindow(_hwnd);
        }
        catch { }
        _hwnd = IntPtr.Zero;
    }
}
