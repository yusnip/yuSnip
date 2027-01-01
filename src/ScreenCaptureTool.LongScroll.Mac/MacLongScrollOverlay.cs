using System;
using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenCaptureTool.Platform;
using DrawingRectangle = System.Drawing.Rectangle;
using Brushes = Avalonia.Media.Brushes;
using Color = Avalonia.Media.Color;
using Pen = Avalonia.Media.Pen;
using SolidColorBrush = Avalonia.Media.SolidColorBrush;

namespace ScreenCaptureTool.LongScroll.Windows;

/// <summary>
/// macOS implementation of the long-scroll selection overlay. It is a click-through,
/// non-activating Avalonia window that draws the dim mask and selection border only;
/// the capture region itself stays fully reachable by the underlying app so scrolling works.
/// </summary>
public sealed class NativeLongScrollOverlay : IDisposable
{
    private const int MinSelectionPx = 32;
    private readonly object _gate = new();
    private DrawingRectangle _region;
    private readonly DrawingRectangle _captureMonitor;
    private ScrollAxis _axis;
    private int _scrollDirection = 1;
    private int _selectionShiftAlong;
    private OverlayWindow? _window;
    private bool _disposed;

    public NativeLongScrollOverlay(DrawingRectangle region)
        : this(region, ScrollAxis.Vertical) { }

    public NativeLongScrollOverlay(DrawingRectangle region, ScrollAxis axis)
    {
        _region = region.Width > 0 && region.Height > 0 ? region : new DrawingRectangle(100, 100, 320, 240);
        _axis = axis;
        _captureMonitor = FindCaptureMonitor(_region);
    }

    public void SetScrollDirection(int dir)
    {
        lock (_gate) _scrollDirection = dir < 0 ? -1 : 1;
    }

    public void Show()
    {
        if (_disposed) return;
        void ShowOnUi()
        {
            if (_window != null) return;
            var virt = MonitorHelper.GetVirtualScreenRect();
            var (ox, oy) = MacNative.PixelsToPoints(virt.X, virt.Y);
            var (rx, ry) = MacNative.PixelsToPoints(virt.Right, virt.Bottom);
            var win = new OverlayWindow(this, virt)
            {
                Position = new PixelPoint((int)Math.Round(ox), (int)Math.Round(oy)),
                Width = Math.Max(1, rx - ox),
                Height = Math.Max(1, ry - oy),
            };
            win.Opened += (_, _) =>
            {
                try
                {
                    IntPtr hwnd = win.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    var macVirt = MonitorHelper.GetVirtualScreenRect();
                    var (ox, oy) = MacNative.PixelsToPoints(macVirt.X, macVirt.Y);
                    var (rx, ry) = MacNative.PixelsToPoints(macVirt.Right, macVirt.Bottom);
                    MacNative.ysm_window_set_overlay_frame(hwnd, ox, oy, rx - ox, ry - oy);
                    WindowHelper.MakeToolWindowNoActivate(hwnd, transparent: true);
                    WindowHelper.MakeHitTestTransparent(hwnd);
                    WindowHelper.ForceTopmost(hwnd);
                    // Reassert click-through after Avalonia/AppKit finishes applying visibility/order
                    // changes from this frame, otherwise the full-screen overlay can swallow scrolls.
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            IntPtr h2 = win.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                            WindowHelper.MakeToolWindowNoActivate(h2, transparent: true);
                            WindowHelper.MakeHitTestTransparent(h2);
                            WindowHelper.ForceTopmost(h2);
                        }
                        catch { }
                    }, DispatcherPriority.Background);
                }
                catch (Exception ex) { ScreenCaptureTool.Core.AppLogger.Warn("LongScrollOverlay(macOS) 初始化失败：" + ex.Message); }
            };
            _window = win;
            win.Show();
        }
        if (Dispatcher.UIThread.CheckAccess()) ShowOnUi();
        else Dispatcher.UIThread.InvokeAsync(ShowOnUi);
    }

    public void BringToTop()
    {
        if (_disposed) return;
        void TopOnUi()
        {
            try
            {
                if (_window == null) return;
                IntPtr hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                WindowHelper.ForceTopmost(hwnd);
            }
            catch { }
        }
        if (Dispatcher.UIThread.CheckAccess()) TopOnUi();
        else Dispatcher.UIThread.Post(TopOnUi);
    }

    public void HideImmediately()
    {
        void HideOnUi()
        {
            try { _window?.Hide(); } catch { }
        }
        if (Dispatcher.UIThread.CheckAccess()) HideOnUi();
        else Dispatcher.UIThread.Post(HideOnUi, DispatcherPriority.Send);
    }

    public int ShiftSelectionY(int totalOffset) => ShiftSelection(ScrollAxis.Vertical, totalOffset);

    public int ShiftSelection(ScrollAxis axis, int totalOffset)
    {
        if (_disposed) return 0;
        int applied;
        lock (_gate)
        {
            _axis = axis;
            applied = ClampSelectionShift(axis, totalOffset);
            _selectionShiftAlong = applied;
        }
        Refresh();
        return applied;
    }

    public int GetSelectionShiftY() => GetSelectionShift(ScrollAxis.Vertical);

    public int GetSelectionShift(ScrollAxis axis)
    {
        lock (_gate) return _axis == axis ? _selectionShiftAlong : 0;
    }

    public void ResetSelectionY() => ResetSelection(ScrollAxis.Vertical);

    public void ResetSelection(ScrollAxis axis) => ShiftSelection(axis, 0);

    /// <summary>Positive delta crops/shrinks; negative extends. Same semantics as the Win32 overlay.</summary>
    public void CommitCrop(int topDelta, int bottomDelta) => CommitCrop(ScrollAxis.Vertical, topDelta, bottomDelta);

    public void CommitCrop(ScrollAxis axis, int topDelta, int bottomDelta)
    {
        if (_disposed) return;
        lock (_gate)
        {
            _axis = axis;
            if (topDelta != 0 || bottomDelta != 0)
            {
                if (axis == ScrollAxis.Horizontal)
                {
                    int newW = Math.Max(2, _region.Width - topDelta - bottomDelta);
                    int nx = _region.X + topDelta;
                    // Keep the region inside its monitor when extending.
                    nx = Math.Max(_captureMonitor.Left, Math.Min(nx, _captureMonitor.Right - newW));
                    _region = new DrawingRectangle(nx, _region.Y, newW, _region.Height);
                }
                else
                {
                    int newH = Math.Max(2, _region.Height - topDelta - bottomDelta);
                    int ny = _region.Y + topDelta;
                    ny = Math.Max(_captureMonitor.Top, Math.Min(ny, _captureMonitor.Bottom - newH));
                    _region = new DrawingRectangle(_region.X, ny, _region.Width, newH);
                }
            }
            _selectionShiftAlong = 0;
        }
        Refresh();
    }

    internal (DrawingRectangle Region, ScrollAxis Axis, int Shift, int Direction) Snapshot()
    {
        lock (_gate) return (_region, _axis, _selectionShiftAlong, _scrollDirection);
    }

    private int ClampSelectionShift(ScrollAxis axis, int offset)
    {
        if (axis == ScrollAxis.Horizontal)
        {
            int minWidth = Math.Min(MinSelectionPx, Math.Max(1, _region.Width));
            if (_scrollDirection < 0)
                return Math.Clamp(offset, _captureMonitor.Left - _region.Left, _region.Width - minWidth);
            return Math.Clamp(offset, minWidth - _region.Width, _captureMonitor.Right - _region.Right);
        }
        int minHeight = Math.Min(MinSelectionPx, Math.Max(1, _region.Height));
        if (_scrollDirection < 0)
            return Math.Clamp(offset, _captureMonitor.Top - _region.Top, _region.Height - minHeight);
        return Math.Clamp(offset, minHeight - _region.Height, _captureMonitor.Bottom - _region.Bottom);
    }

    private void Refresh()
    {
        void RefreshOnUi() { try { _window?.InvalidateOverlay(); } catch { } }
        if (Dispatcher.UIThread.CheckAccess()) RefreshOnUi();
        else Dispatcher.UIThread.Post(RefreshOnUi);
    }

    private static DrawingRectangle FindCaptureMonitor(DrawingRectangle region)
    {
        try
        {
            var monitors = MonitorHelper.GetMonitorRects();
            int cx = region.Left + region.Width / 2, cy = region.Top + region.Height / 2;
            foreach (var m in monitors) if (m.Contains(cx, cy)) return m;
            foreach (var m in monitors) if (m.IntersectsWith(region)) return m;
        }
        catch { }
        return MonitorHelper.GetVirtualScreenRect();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        void CloseOnUi()
        {
            try { _window?.Close(); } catch { }
            _window = null;
        }
        if (Dispatcher.UIThread.CheckAccess()) CloseOnUi();
        else Dispatcher.UIThread.Post(CloseOnUi);
    }

    private sealed class OverlayWindow : Window
    {
        private readonly OverlayCanvas _canvas;
        public OverlayWindow(NativeLongScrollOverlay owner, DrawingRectangle virtualScreenPx)
        {
            SystemDecorations = SystemDecorations.None;
            CanResize = false;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            _canvas = new OverlayCanvas(owner, virtualScreenPx);
            Content = _canvas;
        }
        public void InvalidateOverlay() => _canvas.InvalidateVisual();
    }

    private sealed class OverlayCanvas : Control
    {
        private readonly NativeLongScrollOverlay _owner;
        private readonly DrawingRectangle _virt;
        public OverlayCanvas(NativeLongScrollOverlay owner, DrawingRectangle virtualScreenPx)
        {
            _owner = owner;
            _virt = virtualScreenPx;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
            var snap = _owner.Snapshot();
            var r = snap.Region;
            if (snap.Axis == ScrollAxis.Horizontal)
            {
                if (snap.Shift < 0) { int d = snap.Shift; r = new DrawingRectangle(r.X + d, r.Y, Math.Max(1, r.Width - d), r.Height); }
                else { r = new DrawingRectangle(r.X, r.Y, Math.Max(1, r.Width + snap.Shift), r.Height); }
            }
            else
            {
                if (snap.Shift < 0) { int d = snap.Shift; r = new DrawingRectangle(r.X, r.Y + d, r.Width, Math.Max(1, r.Height - d)); }
                else { r = new DrawingRectangle(r.X, r.Y, r.Width, Math.Max(1, r.Height + snap.Shift)); }
            }

            double sx = _virt.Width > 0 ? Bounds.Width / _virt.Width : 1.0;
            double sy = _virt.Height > 0 ? Bounds.Height / _virt.Height : 1.0;
            double x = (r.X - _virt.X) * sx;
            double y = (r.Y - _virt.Y) * sy;
            double w = Math.Max(1, r.Width * sx);
            double h = Math.Max(1, r.Height * sy);
            var hole = new Rect(x, y, w, h);

            var mask = new SolidColorBrush(Color.FromArgb(86, 0, 0, 0));
            if (hole.Top > 0) context.FillRectangle(mask, new Rect(0, 0, Bounds.Width, hole.Top));
            if (hole.Bottom < Bounds.Height) context.FillRectangle(mask, new Rect(0, hole.Bottom, Bounds.Width, Bounds.Height - hole.Bottom));
            if (hole.Left > 0) context.FillRectangle(mask, new Rect(0, hole.Top, hole.Left, hole.Height));
            if (hole.Right < Bounds.Width) context.FillRectangle(mask, new Rect(hole.Right, hole.Top, Bounds.Width - hole.Right, hole.Height));

            var border = new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x88, 0xFF)), 2.0);
            context.DrawRectangle(null, border, hole);
            var dash = new Pen(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), 1.0,
                new DashStyle(new double[] { 4, 2 }, 0));
            context.DrawRectangle(null, dash, hole.Deflate(3));
        }
    }
}
