using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ScreenCaptureTool.Controls;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Platform;
using ScreenCaptureTool.Services;

namespace ScreenCaptureTool.Windows;

/// <summary>
/// 按需弹出的帧率、鼠标回报率与全局钩子诊断悬浮窗。
/// 打开时启动 PerformanceDiagnosticsHub 记录，关闭时立即停止并释放资源，零常驻开销。
/// </summary>
public partial class PerformanceOverlayWindow : Window
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int VisibleSampleCount = 120; // 10Hz * 120 = 最近 12 秒曲线
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    private static readonly Color ColorFps = Color.Parse("#22C55E");
    private static readonly Color ColorFrameMs = Color.Parse("#F59E0B");
    private static readonly Color ColorMouseHz = Color.Parse("#38BDF8");
    private static readonly Color ColorHookMs = Color.Parse("#F472B6");

    private static readonly Color MarkerCapture = Color.Parse("#A78BFA");
    private static readonly Color MarkerStall = Color.Parse("#F59E0B");
    private static readonly Color MarkerHook = Color.Parse("#EF4444");
    private static readonly Color MarkerGc = Color.Parse("#22D3EE");

    private static readonly IBrush DotRecordingBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush DotPausedBrush = new SolidColorBrush(Color.Parse("#F59E0B"));

    private DispatcherTimer? _uiTimer;
    private bool _closed;
    private bool _compact;
    private bool _exporting;
    private bool _frameProbeScheduled;
    private long _lastFrameTicks;
    private IntPtr _openedHwnd;
    private string? _lastExportPath;

    public PerformanceOverlayWindow()
    {
        InitializeComponent();

        ChartFps.ConfigureSeries(
            "FPS", "fps", ColorFps, 60,
            "帧耗时", "ms", ColorFrameMs, 33.3,
            thresholdPrimary: 30, thresholdLabel: "30");
        ChartMouse.ConfigureSeries(
            "鼠标", "Hz", ColorMouseHz, 125,
            "钩子", "ms", ColorHookMs, 1.0);

        Opened += OnOverlayOpened;
        Closed += OnOverlayClosed;

        PlaceInitialPosition();
        PerformanceDiagnosticsHub.StartSession();
        StartTimers();
        RefreshView();
    }

    private void PlaceInitialPosition()
    {
        try
        {
            var screen = Screens.Primary ?? (Screens.All.Count > 0 ? Screens.All[0] : null);
            if (screen == null) return;
            double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var work = screen.WorkingArea;
            int marginPx = (int)Math.Round(24 * scale);
            int widthPx = (int)Math.Round(Width * scale);
            Position = new PixelPoint(
                Math.Max(work.X + marginPx, work.Right - widthPx - marginPx),
                work.Y + marginPx);
        }
        catch { }
    }

    private void OnOverlayOpened(object? sender, EventArgs e)
    {
        IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        _openedHwnd = hwnd;
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                // 截图时自动排除本诊断浮窗，避免污染被测画面。
                SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            }
            catch { }
            try
            {
                WindowHelper.MakeToolWindowNoActivate(hwnd, transparent: false);
                WindowHelper.SetPriorityTopmostWindow(hwnd);
                WindowHelper.EnforceTopmost(hwnd);
            }
            catch { }
        }
        ScheduleFrameProbe();
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _uiTimer?.Stop();
        _uiTimer = null;
        if (_openedHwnd != IntPtr.Zero)
        {
            try { WindowHelper.ClearPriorityTopmostWindow(_openedHwnd); } catch { }
            try { WindowHelper.StopEnforceTopmost(_openedHwnd); } catch { }
        }
        PerformanceDiagnosticsHub.StopSession();
    }

    private void StartTimers()
    {
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
        {
            if (!_closed) RefreshView();
        });
        _uiTimer.Start();
    }

    private void ScheduleFrameProbe()
    {
        if (_closed || _frameProbeScheduled) return;
        _frameProbeScheduled = true;
        RequestAnimationFrame(_ =>
        {
            _frameProbeScheduled = false;
            if (_closed) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastFrameTicks != 0)
            {
                double dtMs = (now - _lastFrameTicks) * MsPerTick;
                PerformanceDiagnosticsHub.RecordUiFrame(dtMs);
            }
            _lastFrameTicks = now;
            ScheduleFrameProbe();
        });
    }

    private void RefreshView()
    {
        var view = PerformanceDiagnosticsHub.GetLatestView(VisibleSampleCount, 80);
        var s = view.Summary;
        var h = view.HookSnapshot;

        StatusDot.Fill = view.IsPaused ? DotPausedBrush : DotRecordingBrush;
        BtnPause.Content = view.IsPaused ? "继续" : "暂停";
        var ts = TimeSpan.FromSeconds(Math.Max(0, view.ElapsedSec));
        TxtElapsed.Text = ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");

        double curFps = view.Samples.Length > 0 ? view.Samples[^1].UiFps : 0;
        double curFrameMs = view.Samples.Length > 0 ? view.Samples[^1].FrameTimeMaxMs : 0;
        double curDelayMs = view.Samples.Length > 0 ? view.Samples[^1].UiDispatchDelayMs : 0;
        double curMoveHz = view.Samples.Length > 0 ? view.Samples[^1].MouseMoveHz : 0;
        double curRawHz = view.Samples.Length > 0 ? view.Samples[^1].RawMouseHz : 0;
        double curGapMs = view.Samples.Length > 0 ? view.Samples[^1].MouseMaxGapMs : 0;
        double curMouseHookAvg = view.Samples.Length > 0 ? view.Samples[^1].MouseHookAvgMs : 0;
        double curMouseHookMax = view.Samples.Length > 0 ? view.Samples[^1].MouseHookMaxMs : 0;
        double curKbdHookMax = view.Samples.Length > 0 ? view.Samples[^1].KbdHookMaxMs : 0;
        double curManagedMb = view.Samples.Length > 0 ? view.Samples[^1].ManagedMb : 0;
        double curWsMb = view.Samples.Length > 0 ? view.Samples[^1].WorkingSetMb : 0;

        TxtSumFps.Text = $"{curFps:F0}";
        TxtSumFrame.Text = $"{curFrameMs:F1} ms";
        TxtSumMouse.Text = $"{curMoveHz:F0} Hz";
        TxtSumHook.Text = $"{Math.Max(curMouseHookMax, curKbdHookMax):F2} ms";

        if (_compact) return;

        TxtCardFpsLine1.Text = $"均 {s.AvgFps:F0} · 低 {s.MinFps:F0} · 屏 {s.MonitorRefreshHz:0.#}Hz";
        TxtCardFpsLine2.Text = $"P95 {s.P95FrameTimeMs:F1}ms · 掉帧 {s.TotalDroppedFrames}";
        TxtCardFpsLine3.Text = $"调度 {curDelayMs:F1}ms · 卡顿 {s.StallCount}次";

        TxtCardMouseLine1.Text = $"LL {curMoveHz:F0}Hz · Raw {curRawHz:F0}Hz";
        TxtCardMouseLine2.Text = $"间隔 {curGapMs:F1}ms (峰 {s.MaxMouseGapMs:F0})";
        TxtCardMouseLine3.Text = $"鼠钩 {curMouseHookAvg:F2}/{curMouseHookMax:F2} · 键 {curKbdHookMax:F2}";

        string rawFlag = (h.RawKbdActive ? "K" : "-") + (h.RawMouseActive ? "M" : "-");
        TxtCardHookLine1.Text = $"M#{(h.MouseHookActive ? h.MouseHookGen : 0)} K#{(h.KeyboardHookActive ? h.KeyboardHookGen : 0)} · Raw:{rawFlag}";
        string qText = h.QuickerPids.Length > 0 ? $"运行({h.QuickerPids[0]})" : "未运行";
        if (h.YieldedToPeer) qText += " 已让出";
        else if (h.PeerClaimedPrefix) qText += " 共存";
        TxtCardHookLine2.Text = $"Quicker: {qText}";
        TxtCardHookLine3.Text = $"状态: {h.PrefixState}" + (h.PrefixDisabled ? "(冷却)" : "") + $" P:{h.PhysicalKeyCount} S:{h.SharedHeldCount}";

        TxtCardMemLine1.Text = $"堆 {curManagedMb:F0}MB · WS {curWsMb:F0}MB";
        TxtCardMemLine2.Text = $"GC: {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}";
        TxtCardMemLine3.Text = $"样本 {s.SampleCount} · 事件 {s.EventCount}";

        // 构建双曲线数据与事件标记
        int len = view.Samples.Length;
        var fpsArr = new double[len];
        var frameArr = new double[len];
        var mouseArr = new double[len];
        var hookArr = new double[len];
        for (int i = 0; i < len; i++)
        {
            var pt = view.Samples[i];
            fpsArr[i] = pt.UiFps;
            frameArr[i] = Math.Max(pt.FrameTimeMaxMs, pt.UiDispatchDelayMs);
            mouseArr[i] = Math.Max(pt.MouseMoveHz, pt.RawMouseHz);
            hookArr[i] = Math.Max(pt.MouseHookMaxMs, pt.KbdHookMaxMs);
        }

        var markers = new List<PerformanceChartControl.EventMarker>();
        if (len > 0)
        {
            double firstSec = view.Samples[0].ElapsedSec;
            double lastSec = view.Samples[^1].ElapsedSec;
            for (int i = 0; i < view.Events.Length; i++)
            {
                var ev = view.Events[i];
                if (ev.ElapsedSec < firstSec || ev.ElapsedSec > lastSec + 0.2) continue;
                int idx = FindNearestSampleIndex(view.Samples, ev.ElapsedSec);
                Color mc = ev.Category switch
                {
                    "Capture" => MarkerCapture,
                    "Stall" => MarkerStall,
                    "Hook" or "Quicker" => MarkerHook,
                    "GC" => MarkerGc,
                    _ => Color.Parse("#94A3B8"),
                };
                if (ev.Category is "Capture" or "Stall" or "Hook" or "Quicker" or "GC")
                    markers.Add(new PerformanceChartControl.EventMarker(idx, mc, ev.Title));
            }
        }
        var markerArr = markers.ToArray();

        ChartFps.UpdateData(fpsArr, curFps, frameArr, Math.Max(curFrameMs, curDelayMs), markerArr, VisibleSampleCount);
        ChartMouse.UpdateData(mouseArr, Math.Max(curMoveHz, curRawHz), hookArr, Math.Max(curMouseHookMax, curKbdHookMax), markerArr, VisibleSampleCount);

        // 最近 4 条事件
        if (view.Events.Length == 0)
        {
            TxtRecentEvents.Text = "暂无事件";
        }
        else
        {
            var sb = new StringBuilder();
            int start = Math.Max(0, view.Events.Length - 4);
            for (int i = view.Events.Length - 1; i >= start; i--)
            {
                var ev = view.Events[i];
                if (sb.Length > 0) sb.AppendLine();
                sb.Append('[').Append(ev.ElapsedSec.ToString("F1")).Append("s] ")
                  .Append(ev.Title);
                if (!string.IsNullOrEmpty(ev.Detail))
                    sb.Append(" · ").Append(ev.Detail);
            }
            TxtRecentEvents.Text = sb.ToString();
        }
    }

    private static int FindNearestSampleIndex(PerformanceDiagnosticsHub.PerfSample[] samples, double elapsedSec)
    {
        int lo = 0, hi = samples.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (samples[mid].ElapsedSec < elapsedSec) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            // 点在按钮及其内部子元素上不触发拖拽
            if (e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
            BeginMoveDrag(e);
        }
    }

    private void OnPauseClick(object? sender, RoutedEventArgs e)
    {
        PerformanceDiagnosticsHub.SetPaused(!PerformanceDiagnosticsHub.IsPaused);
        RefreshView();
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        PerformanceDiagnosticsHub.Clear();
        ShowFooter("已清空采样与事件", showOpenBtn: false);
        RefreshView();
    }

    private void OnRefreshHooksClick(object? sender, RoutedEventArgs e)
    {
        bool ok = (Application.Current as App)?.ForceRefreshGlobalMouseHooks() ?? false;
        ShowFooter(ok ? "已刷新全局键鼠钩子监听" : "当前无激活的全局键鼠钩子", showOpenBtn: false);
        RefreshView();
    }

    private void OnCompactClick(object? sender, RoutedEventArgs e)
    {
        _compact = !_compact;
        ExpandedBody.IsVisible = !_compact;
        BtnCompact.Content = _compact ? "展开" : "精简";
        if (!_compact) RefreshView();
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        if (_exporting || _closed) return;
        _exporting = true;
        BtnExport.IsEnabled = false;

        bool wasPaused = PerformanceDiagnosticsHub.IsPaused;
        bool wasTopmost = Topmost;
        Window? tempHost = null;

        try
        {
            AppLogger.Info("PerformanceOverlayWindow: 请求导出性能诊断记录");
            if (!wasPaused) PerformanceDiagnosticsHub.SetPaused(true);

            // 暂退置顶守卫，防止系统保存对话框被悬浮窗压住或因 WS_EX_NOACTIVATE owner 静默失败。
            if (_openedHwnd != IntPtr.Zero)
            {
                try { WindowHelper.ClearPriorityTopmostWindow(_openedHwnd); } catch { }
                try { WindowHelper.StopEnforceTopmost(_openedHwnd); } catch { }
            }
            Topmost = false;

            // 使用独立可激活的临时宿主窗弹出系统「另存为」对话框，支持自由选择保存位置。
            tempHost = new Window
            {
                Width = 1,
                Height = 1,
                Opacity = 0,
                ShowInTaskbar = false,
                SystemDecorations = SystemDecorations.None,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Title = "导出性能诊断记录",
            };
            tempHost.Show();
            WindowPresentationHelper.BringToForeground(tempHost);

            var sp = tempHost.StorageProvider;
            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            IStorageFolder? startFolder = null;
            if (!string.IsNullOrEmpty(desktopDir) && Directory.Exists(desktopDir))
            {
                try { startFolder = await sp.TryGetFolderFromPathAsync(desktopDir); } catch { }
            }

            string defaultName = $"yusnip-perf-{DateTime.Now:yyyyMMdd-HHmmss}";
            var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出性能诊断记录",
                SuggestedFileName = defaultName,
                SuggestedStartLocation = startFolder,
                DefaultExtension = "json",
                ShowOverwritePrompt = true,
                FileTypeChoices =
                [
                    new FilePickerFileType("JSON 完整诊断报告 (*.json)") { Patterns = ["*.json"] },
                    new FilePickerFileType("CSV 时序数据 (*.csv)") { Patterns = ["*.csv"] },
                ],
            });

            if (file == null)
            {
                AppLogger.Info("PerformanceOverlayWindow: 用户取消导出");
                ShowFooter("已取消导出", showOpenBtn: false);
                return;
            }

            string? path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                try { path = file.Path.LocalPath; } catch { }
            }
            if (string.IsNullOrEmpty(path))
            {
                ShowFooter("导出失败：无法获取保存路径", showOpenBtn: false);
                return;
            }

            (int sampleCount, int eventCount) result;
            if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                result = PerformanceDiagnosticsHub.ExportCsv(path);
            }
            else
            {
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    path += ".json";
                result = PerformanceDiagnosticsHub.ExportJson(path);
            }

            _lastExportPath = path;
            AppLogger.Info($"PerformanceOverlayWindow: 已导出 {result.sampleCount} 采样 / {result.eventCount} 事件 → {path}");
            ShowFooter($"已导出 {result.sampleCount} 采样 / {result.eventCount} 事件 → {Path.GetFileName(path)}", showOpenBtn: true, tooltip: path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("PerformanceOverlayWindow.OnExportClick 失败：" + ex.Message);
            ShowFooter("导出失败：" + ex.Message, showOpenBtn: false);
        }
        finally
        {
            try { tempHost?.Close(); } catch { }
            if (!_closed)
            {
                Topmost = wasTopmost;
                if (_openedHwnd != IntPtr.Zero)
                {
                    try
                    {
                        WindowHelper.MakeToolWindowNoActivate(_openedHwnd, transparent: false);
                        WindowHelper.SetPriorityTopmostWindow(_openedHwnd);
                        WindowHelper.EnforceTopmost(_openedHwnd);
                    }
                    catch { }
                }
                if (!wasPaused) PerformanceDiagnosticsHub.SetPaused(false);
                BtnExport.IsEnabled = true;
            }
            _exporting = false;
        }
    }

    private void OnOpenExportLocationClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastExportPath) || !File.Exists(_lastExportPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_lastExportPath}\"",
                UseShellExecute = true,
            });
        }
        catch { }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void ShowFooter(string message, bool showOpenBtn, string? tooltip = null)
    {
        TxtFooterStatus.Text = message;
        ToolTip.SetTip(TxtFooterStatus, tooltip ?? message);
        BtnOpenExportLocation.IsVisible = showOpenBtn;
        StatusFooter.IsVisible = true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
