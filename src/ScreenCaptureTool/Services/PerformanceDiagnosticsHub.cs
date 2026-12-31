using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Avalonia.Threading;
using ScreenCaptureTool.Core;

namespace ScreenCaptureTool.Services;

/// <summary>
/// 帧率、鼠标回报率、全局钩子耗时与 Quicker 共存状态的按需诊断记录中心。
/// 仅在诊断悬浮窗打开期间启用定时器与缓冲；关闭时零定时器、零内存驻留、零热路径开销。
/// </summary>
internal static class PerformanceDiagnosticsHub
{
    internal readonly record struct PerfSample(
        long TimestampUtcMs,
        double ElapsedSec,
        double UiFps,
        double FrameTimeMs,
        double FrameTimeMaxMs,
        double UiDispatchDelayMs,
        double MonitorRefreshHz,
        double MouseMoveHz,
        double RawMouseHz,
        double MouseMaxGapMs,
        double MouseHookAvgMs,
        double MouseHookMaxMs,
        double KbdHookAvgMs,
        double KbdHookMaxMs,
        int DroppedFrames,
        double ManagedMb,
        double WorkingSetMb,
        int Gc0Delta,
        int Gc1Delta,
        int Gc2Delta,
        string HookState);

    internal readonly record struct PerfEvent(
        long TimestampUtcMs,
        double ElapsedSec,
        string Category,
        string Severity,
        string Title,
        string Detail);

    internal readonly record struct HookDiagnosticSnapshot(
        bool MouseHookActive,
        bool KeyboardHookActive,
        int MouseHookGen,
        int KeyboardHookGen,
        bool RawKbdActive,
        bool RawMouseActive,
        bool PrefixDisabled,
        bool PeerClaimedPrefix,
        bool YieldedToPeer,
        string PrefixState,
        int PhysicalKeyCount,
        int SharedHeldCount,
        int[] QuickerPids,
        string LastHookEvent);

    internal readonly record struct PerfSummary(
        double DurationSec,
        int SampleCount,
        int EventCount,
        double AvgFps,
        double MinFps,
        double P95FrameTimeMs,
        double MaxFrameTimeMs,
        double MaxUiDelayMs,
        int TotalDroppedFrames,
        double PeakMouseMoveHz,
        double PeakRawMouseHz,
        double MaxMouseGapMs,
        double PeakMouseHookMs,
        double PeakKbdHookMs,
        int StallCount,
        double MonitorRefreshHz);

    internal readonly record struct PerfLatestView(
        PerfSample[] Samples,
        PerfEvent[] Events,
        PerfSummary Summary,
        HookDiagnosticSnapshot HookSnapshot,
        bool IsRecording,
        bool IsPaused,
        double ElapsedSec);

    private const int MaxSamples = 36_000; // 10Hz * 3600s = 1 小时
    private const int MaxEvents = 2_000;
    private const int SamplerIntervalMs = 100;
    private const int UiProbeIntervalMs = 50;
    private const double DropThresholdMs = 33.34;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    public static volatile bool IsRecording;
    private static volatile bool _isPaused;
    public static bool IsPaused => _isPaused;

    public static event Action? StateChanged;

    private static readonly object _dataGate = new();
    private static readonly List<PerfSample> _samples = new(1024);
    private static readonly List<PerfEvent> _events = new(128);

    // 采样窗口累计器（受 _counterGate 保护，写入仅在 IsRecording && !_isPaused 时发生）
    private static readonly object _counterGate = new();
    private static int _winUiFrames;
    private static double _winUiFrameSumMs;
    private static double _winUiFrameMaxMs;
    private static int _winDroppedFrames;
    private static double _winUiDelayMaxMs;
    private static int _winMouseMoves;
    private static long _lastMouseMoveTicks;
    private static double _winMouseMaxGapMs;
    private static int _winMouseHookCount;
    private static double _winMouseHookSumMs;
    private static double _winMouseHookMaxMs;
    private static int _winKbdHookCount;
    private static double _winKbdHookSumMs;
    private static double _winKbdHookMaxMs;
    private static int _rawMouseCount;

    private static Timer? _samplerTimer;
    private static Timer? _uiProbeTimer;
    private static long _uiProbePendingTicks;
    private static long _sessionStartTicks;
    private static long _lastSampleTicks;
    private static double _monitorRefreshHz = 60.0;
    private static int _lastGc0, _lastGc1, _lastGc2;
    private static int _totalStalls;
    private static int _totalDropped;
    private static Func<HookDiagnosticSnapshot>? _hookSnapshotProvider;

    private static readonly HookDiagnosticSnapshot EmptyHookSnapshot = new(
        false, false, 0, 0, false, false, false, false, false, "Idle", 0, 0, Array.Empty<int>(), "");

    public static void SetHookSnapshotProvider(Func<HookDiagnosticSnapshot>? provider)
    {
        Volatile.Write(ref _hookSnapshotProvider, provider);
    }

    public static void StartSession()
    {
        if (IsRecording) return;

        lock (_dataGate)
        {
            _samples.Clear();
            _events.Clear();
        }
        ResetWindowCountersLocked();

        long now = Stopwatch.GetTimestamp();
        _sessionStartTicks = now;
        _lastSampleTicks = now;
        _uiProbePendingTicks = 0;
        _lastGc0 = GC.CollectionCount(0);
        _lastGc1 = GC.CollectionCount(1);
        _lastGc2 = GC.CollectionCount(2);
        _totalStalls = 0;
        _totalDropped = 0;
        _monitorRefreshHz = QueryMonitorRefreshHz();
        _isPaused = false;
        IsRecording = true;

        _uiProbeTimer = new Timer(OnUiProbeTick, null, UiProbeIntervalMs, UiProbeIntervalMs);
        _samplerTimer = new Timer(OnSamplerTick, null, SamplerIntervalMs, SamplerIntervalMs);

        RecordEvent("System", "Info", "MonitorStarted",
            $"刷新率 {_monitorRefreshHz:0.#}Hz · 采样 10Hz · UI 探测 50ms");
        StateChanged?.Invoke();
    }

    public static void StopSession()
    {
        if (!IsRecording) return;
        IsRecording = false;
        _isPaused = false;

        Timer? probe = Interlocked.Exchange(ref _uiProbeTimer, null);
        probe?.Dispose();
        Timer? sampler = Interlocked.Exchange(ref _samplerTimer, null);
        sampler?.Dispose();
        Interlocked.Exchange(ref _uiProbePendingTicks, 0);

        lock (_dataGate)
        {
            _samples.Clear();
            _samples.TrimExcess();
            _events.Clear();
            _events.TrimExcess();
        }
        ResetWindowCountersLocked();
        StateChanged?.Invoke();
    }

    public static void SetPaused(bool paused)
    {
        if (!IsRecording || _isPaused == paused) return;
        _isPaused = paused;
        if (!paused)
        {
            _lastSampleTicks = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _lastMouseMoveTicks, 0);
        }
        RecordEventInternal("System", "Info", paused ? "MonitorPaused" : "MonitorResumed", "");
        StateChanged?.Invoke();
    }

    public static void Clear()
    {
        if (!IsRecording) return;
        lock (_dataGate)
        {
            _samples.Clear();
            _events.Clear();
        }
        ResetWindowCountersLocked();
        long now = Stopwatch.GetTimestamp();
        _sessionStartTicks = now;
        _lastSampleTicks = now;
        _lastGc0 = GC.CollectionCount(0);
        _lastGc1 = GC.CollectionCount(1);
        _lastGc2 = GC.CollectionCount(2);
        _totalStalls = 0;
        _totalDropped = 0;
        RecordEvent("System", "Info", "MonitorCleared", "已清空历史采样与事件");
    }

    public static void RecordUiFrame(double frameDeltaMs)
    {
        if (!IsRecording || _isPaused || frameDeltaMs <= 0 || frameDeltaMs > 10_000) return;
        lock (_counterGate)
        {
            _winUiFrames++;
            _winUiFrameSumMs += frameDeltaMs;
            if (frameDeltaMs > _winUiFrameMaxMs) _winUiFrameMaxMs = frameDeltaMs;
            if (frameDeltaMs >= DropThresholdMs) _winDroppedFrames++;
        }
    }

    public static void RecordMouseHookCallback(double durationMs, bool isMove, long nowTicks)
    {
        if (!IsRecording || _isPaused) return;
        double gapMs = 0;
        if (isMove)
        {
            long prev = Interlocked.Exchange(ref _lastMouseMoveTicks, nowTicks);
            if (prev != 0)
            {
                double delta = (nowTicks - prev) * MsPerTick;
                if (delta is > 0 and < 2000) gapMs = delta;
            }
        }
        lock (_counterGate)
        {
            _winMouseHookCount++;
            _winMouseHookSumMs += durationMs;
            if (durationMs > _winMouseHookMaxMs) _winMouseHookMaxMs = durationMs;
            if (isMove)
            {
                _winMouseMoves++;
                if (gapMs > _winMouseMaxGapMs) _winMouseMaxGapMs = gapMs;
            }
        }
    }

    public static void RecordRawMousePacket()
    {
        if (!IsRecording || _isPaused) return;
        Interlocked.Increment(ref _rawMouseCount);
    }

    public static void RecordKeyboardHookCallback(double durationMs)
    {
        if (!IsRecording || _isPaused) return;
        lock (_counterGate)
        {
            _winKbdHookCount++;
            _winKbdHookSumMs += durationMs;
            if (durationMs > _winKbdHookMaxMs) _winKbdHookMaxMs = durationMs;
        }
    }

    public static void RecordUiStall(double delayMs, bool ongoing)
    {
        if (!IsRecording || _isPaused) return;
        Interlocked.Increment(ref _totalStalls);
        RecordEvent("Stall", "Warn",
            ongoing ? "UI无响应(持续)" : "UI卡顿(已恢复)",
            $"{delayMs:F0}ms");
    }

    public static void RecordGc(string reason, double durationMs, long managedBytes, long workingSetBytes)
    {
        if (!IsRecording || _isPaused) return;
        RecordEvent("GC", durationMs >= 50 ? "Warn" : "Info",
            $"GC({reason})",
            $"耗时 {durationMs:F0}ms · 托管 {managedBytes / (1024.0 * 1024.0):F1}MB · 工作集 {workingSetBytes / (1024.0 * 1024.0):F0}MB");
    }

    public static void RecordEvent(string category, string severity, string title, string detail = "")
    {
        if (!IsRecording || _isPaused) return;
        RecordEventInternal(category, severity, title, detail);
    }

    private static void RecordEventInternal(string category, string severity, string title, string detail)
    {
        long start = _sessionStartTicks;
        double elapsed = start == 0 ? 0 : (Stopwatch.GetTimestamp() - start) * MsPerTick / 1000.0;
        var ev = new PerfEvent(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), elapsed, category, severity, title, detail);
        lock (_dataGate)
        {
            if (_events.Count >= MaxEvents)
                _events.RemoveAt(0);
            _events.Add(ev);
        }
    }

    private static void OnUiProbeTick(object? state)
    {
        if (!IsRecording || _isPaused) return;
        long pending = Interlocked.Read(ref _uiProbePendingTicks);
        if (pending != 0)
        {
            double waited = (Stopwatch.GetTimestamp() - pending) * MsPerTick;
            lock (_counterGate)
            {
                if (waited > _winUiDelayMaxMs) _winUiDelayMaxMs = waited;
            }
            return;
        }
        Interlocked.Exchange(ref _uiProbePendingTicks, Stopwatch.GetTimestamp());
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                long postedAt = Interlocked.Exchange(ref _uiProbePendingTicks, 0);
                if (postedAt == 0 || !IsRecording || _isPaused) return;
                double delay = (Stopwatch.GetTimestamp() - postedAt) * MsPerTick;
                lock (_counterGate)
                {
                    if (delay > _winUiDelayMaxMs) _winUiDelayMaxMs = delay;
                }
            }, DispatcherPriority.Normal);
        }
        catch
        {
            Interlocked.Exchange(ref _uiProbePendingTicks, 0);
        }
    }

    private static void OnSamplerTick(object? state)
    {
        if (!IsRecording || _isPaused) return;
        try
        {
            long now = Stopwatch.GetTimestamp();
            long prev = Interlocked.Exchange(ref _lastSampleTicks, now);
            double dtSec = Math.Max(0.05, (now - prev) * MsPerTick / 1000.0);
            double elapsedSec = (now - _sessionStartTicks) * MsPerTick / 1000.0;

            int uiFrames, dropped, mouseMoves, mouseHookCount, kbdHookCount;
            double uiFrameSum, uiFrameMax, uiDelayMax, mouseMaxGap, mouseHookSum, mouseHookMax, kbdHookSum, kbdHookMax;
            lock (_counterGate)
            {
                uiFrames = _winUiFrames;
                uiFrameSum = _winUiFrameSumMs;
                uiFrameMax = _winUiFrameMaxMs;
                dropped = _winDroppedFrames;
                uiDelayMax = _winUiDelayMaxMs;
                mouseMoves = _winMouseMoves;
                mouseMaxGap = _winMouseMaxGapMs;
                mouseHookCount = _winMouseHookCount;
                mouseHookSum = _winMouseHookSumMs;
                mouseHookMax = _winMouseHookMaxMs;
                kbdHookCount = _winKbdHookCount;
                kbdHookSum = _winKbdHookSumMs;
                kbdHookMax = _winKbdHookMaxMs;

                _winUiFrames = 0;
                _winUiFrameSumMs = 0;
                _winUiFrameMaxMs = 0;
                _winDroppedFrames = 0;
                _winUiDelayMaxMs = 0;
                _winMouseMoves = 0;
                _winMouseMaxGapMs = 0;
                _winMouseHookCount = 0;
                _winMouseHookSumMs = 0;
                _winMouseHookMaxMs = 0;
                _winKbdHookCount = 0;
                _winKbdHookSumMs = 0;
                _winKbdHookMaxMs = 0;
            }
            int rawMouse = Interlocked.Exchange(ref _rawMouseCount, 0);

            double uiFps = uiFrames / dtSec;
            double avgFrameTime = uiFrames > 0 ? uiFrameSum / uiFrames : 0;
            double mouseMoveHz = mouseMoves / dtSec;
            double rawMouseHz = rawMouse / dtSec;
            double mouseHookAvg = mouseHookCount > 0 ? mouseHookSum / mouseHookCount : 0;
            double kbdHookAvg = kbdHookCount > 0 ? kbdHookSum / kbdHookCount : 0;

            int g0 = GC.CollectionCount(0);
            int g1 = GC.CollectionCount(1);
            int g2 = GC.CollectionCount(2);
            int d0 = Math.Max(0, g0 - _lastGc0);
            int d1 = Math.Max(0, g1 - _lastGc1);
            int d2 = Math.Max(0, g2 - _lastGc2);
            _lastGc0 = g0;
            _lastGc1 = g1;
            _lastGc2 = g2;

            if (dropped > 0) Interlocked.Add(ref _totalDropped, dropped);

            double managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            double workingSetMb = 0;
            try
            {
                using var proc = Process.GetCurrentProcess();
                workingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            }
            catch { }

            var hook = ReadHookSnapshot();
            var sample = new PerfSample(
                TimestampUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ElapsedSec: elapsedSec,
                UiFps: uiFps,
                FrameTimeMs: avgFrameTime,
                FrameTimeMaxMs: uiFrameMax,
                UiDispatchDelayMs: uiDelayMax,
                MonitorRefreshHz: _monitorRefreshHz,
                MouseMoveHz: mouseMoveHz,
                RawMouseHz: rawMouseHz,
                MouseMaxGapMs: mouseMaxGap,
                MouseHookAvgMs: mouseHookAvg,
                MouseHookMaxMs: mouseHookMax,
                KbdHookAvgMs: kbdHookAvg,
                KbdHookMaxMs: kbdHookMax,
                DroppedFrames: dropped,
                ManagedMb: managedMb,
                WorkingSetMb: workingSetMb,
                Gc0Delta: d0,
                Gc1Delta: d1,
                Gc2Delta: d2,
                HookState: hook.PrefixState);

            lock (_dataGate)
            {
                if (_samples.Count >= MaxSamples)
                    _samples.RemoveAt(0);
                _samples.Add(sample);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("PerformanceDiagnosticsHub: 采样异常 " + ex.Message);
        }
    }

    private static void ResetWindowCountersLocked()
    {
        lock (_counterGate)
        {
            _winUiFrames = 0;
            _winUiFrameSumMs = 0;
            _winUiFrameMaxMs = 0;
            _winDroppedFrames = 0;
            _winUiDelayMaxMs = 0;
            _winMouseMoves = 0;
            _winMouseMaxGapMs = 0;
            _winMouseHookCount = 0;
            _winMouseHookSumMs = 0;
            _winMouseHookMaxMs = 0;
            _winKbdHookCount = 0;
            _winKbdHookSumMs = 0;
            _winKbdHookMaxMs = 0;
        }
        Interlocked.Exchange(ref _rawMouseCount, 0);
        Interlocked.Exchange(ref _lastMouseMoveTicks, 0);
    }

    public static HookDiagnosticSnapshot ReadHookSnapshot()
    {
        var provider = Volatile.Read(ref _hookSnapshotProvider);
        if (provider == null) return EmptyHookSnapshot;
        try { return provider(); }
        catch { return EmptyHookSnapshot; }
    }

    public static PerfLatestView GetLatestView(int maxSamples, int maxEvents)
    {
        PerfSample[] recentSamples;
        PerfEvent[] recentEvents;
        PerfSummary summary;
        lock (_dataGate)
        {
            int sCount = _samples.Count;
            int sStart = Math.Max(0, sCount - maxSamples);
            int sLen = sCount - sStart;
            recentSamples = sLen > 0 ? new PerfSample[sLen] : Array.Empty<PerfSample>();
            if (sLen > 0) _samples.CopyTo(sStart, recentSamples, 0, sLen);

            int eCount = _events.Count;
            int eStart = Math.Max(0, eCount - maxEvents);
            int eLen = eCount - eStart;
            recentEvents = eLen > 0 ? new PerfEvent[eLen] : Array.Empty<PerfEvent>();
            if (eLen > 0) _events.CopyTo(eStart, recentEvents, 0, eLen);

            summary = ComputeSummaryNoLock();
        }
        double elapsed = _sessionStartTicks == 0 ? 0 : (Stopwatch.GetTimestamp() - _sessionStartTicks) * MsPerTick / 1000.0;
        return new PerfLatestView(recentSamples, recentEvents, summary, ReadHookSnapshot(), IsRecording, _isPaused, elapsed);
    }

    private static PerfSummary ComputeSummaryNoLock()
    {
        int count = _samples.Count;
        if (count == 0)
        {
            return new PerfSummary(0, 0, _events.Count, 0, 0, 0, 0, 0,
                Volatile.Read(ref _totalDropped), 0, 0, 0, 0, 0,
                Volatile.Read(ref _totalStalls), _monitorRefreshHz);
        }

        double fpsSum = 0;
        double minFps = double.MaxValue;
        int fpsValid = 0;
        double maxFrame = 0;
        double maxDelay = 0;
        double peakMoveHz = 0;
        double peakRawHz = 0;
        double maxGap = 0;
        double peakMouseHook = 0;
        double peakKbdHook = 0;
        var frameTimes = new double[count];
        int ftCount = 0;

        for (int i = 0; i < count; i++)
        {
            var s = _samples[i];
            if (s.UiFps > 0.1)
            {
                fpsSum += s.UiFps;
                if (s.UiFps < minFps) minFps = s.UiFps;
                fpsValid++;
            }
            if (s.FrameTimeMaxMs > 0) frameTimes[ftCount++] = s.FrameTimeMaxMs;
            if (s.FrameTimeMaxMs > maxFrame) maxFrame = s.FrameTimeMaxMs;
            if (s.UiDispatchDelayMs > maxDelay) maxDelay = s.UiDispatchDelayMs;
            if (s.MouseMoveHz > peakMoveHz) peakMoveHz = s.MouseMoveHz;
            if (s.RawMouseHz > peakRawHz) peakRawHz = s.RawMouseHz;
            if (s.MouseMaxGapMs > maxGap) maxGap = s.MouseMaxGapMs;
            if (s.MouseHookMaxMs > peakMouseHook) peakMouseHook = s.MouseHookMaxMs;
            if (s.KbdHookMaxMs > peakKbdHook) peakKbdHook = s.KbdHookMaxMs;
        }

        double p95Frame = 0;
        if (ftCount > 0)
        {
            Array.Sort(frameTimes, 0, ftCount);
            int idx = Math.Clamp((int)Math.Ceiling(ftCount * 0.95) - 1, 0, ftCount - 1);
            p95Frame = frameTimes[idx];
        }

        return new PerfSummary(
            DurationSec: _samples[^1].ElapsedSec,
            SampleCount: count,
            EventCount: _events.Count,
            AvgFps: fpsValid > 0 ? fpsSum / fpsValid : 0,
            MinFps: fpsValid > 0 ? minFps : 0,
            P95FrameTimeMs: p95Frame,
            MaxFrameTimeMs: maxFrame,
            MaxUiDelayMs: maxDelay,
            TotalDroppedFrames: Volatile.Read(ref _totalDropped),
            PeakMouseMoveHz: peakMoveHz,
            PeakRawMouseHz: peakRawHz,
            MaxMouseGapMs: maxGap,
            PeakMouseHookMs: peakMouseHook,
            PeakKbdHookMs: peakKbdHook,
            StallCount: Volatile.Read(ref _totalStalls),
            MonitorRefreshHz: _monitorRefreshHz);
    }

    public static (int SampleCount, int EventCount) ExportJson(string filePath)
    {
        PerfSample[] samples;
        PerfEvent[] events;
        PerfSummary summary;
        lock (_dataGate)
        {
            samples = _samples.ToArray();
            events = _events.ToArray();
            summary = ComputeSummaryNoLock();
        }
        var hook = ReadHookSnapshot();

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmpPath = filePath + ".tmp";
        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WritePropertyName("metadata");
            w.WriteStartObject();
            w.WriteString("appVersion", typeof(PerformanceDiagnosticsHub).Assembly.GetName().Version?.ToString() ?? "unknown");
            w.WriteString("osVersion", RuntimeInformation.OSDescription);
            w.WriteString("runtime", RuntimeInformation.FrameworkDescription);
            w.WriteNumber("monitorRefreshHz", Math.Round(_monitorRefreshHz, 2));
            w.WriteString("exportedAt", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            w.WriteNumber("durationSec", Math.Round(summary.DurationSec, 3));
            w.WritePropertyName("quickerPids");
            w.WriteStartArray();
            foreach (int pid in hook.QuickerPids) w.WriteNumberValue(pid);
            w.WriteEndArray();
            w.WritePropertyName("hookSnapshot");
            w.WriteStartObject();
            w.WriteBoolean("mouseHookActive", hook.MouseHookActive);
            w.WriteBoolean("keyboardHookActive", hook.KeyboardHookActive);
            w.WriteNumber("mouseHookGen", hook.MouseHookGen);
            w.WriteNumber("keyboardHookGen", hook.KeyboardHookGen);
            w.WriteBoolean("rawKbdActive", hook.RawKbdActive);
            w.WriteBoolean("rawMouseActive", hook.RawMouseActive);
            w.WriteBoolean("prefixDisabled", hook.PrefixDisabled);
            w.WriteBoolean("peerClaimedPrefix", hook.PeerClaimedPrefix);
            w.WriteBoolean("yieldedToPeer", hook.YieldedToPeer);
            w.WriteString("prefixState", hook.PrefixState);
            w.WriteNumber("physicalKeyCount", hook.PhysicalKeyCount);
            w.WriteNumber("sharedHeldCount", hook.SharedHeldCount);
            w.WriteString("lastHookEvent", hook.LastHookEvent);
            w.WriteEndObject();
            w.WriteEndObject();

            w.WritePropertyName("summary");
            w.WriteStartObject();
            w.WriteNumber("sampleCount", summary.SampleCount);
            w.WriteNumber("eventCount", summary.EventCount);
            w.WriteNumber("avgFps", Math.Round(summary.AvgFps, 2));
            w.WriteNumber("minFps", Math.Round(summary.MinFps, 2));
            w.WriteNumber("p95FrameTimeMs", Math.Round(summary.P95FrameTimeMs, 2));
            w.WriteNumber("maxFrameTimeMs", Math.Round(summary.MaxFrameTimeMs, 2));
            w.WriteNumber("maxUiDelayMs", Math.Round(summary.MaxUiDelayMs, 2));
            w.WriteNumber("totalDroppedFrames", summary.TotalDroppedFrames);
            w.WriteNumber("peakMouseMoveHz", Math.Round(summary.PeakMouseMoveHz, 1));
            w.WriteNumber("peakRawMouseHz", Math.Round(summary.PeakRawMouseHz, 1));
            w.WriteNumber("maxMouseGapMs", Math.Round(summary.MaxMouseGapMs, 2));
            w.WriteNumber("peakMouseHookMs", Math.Round(summary.PeakMouseHookMs, 3));
            w.WriteNumber("peakKbdHookMs", Math.Round(summary.PeakKbdHookMs, 3));
            w.WriteNumber("stallCount", summary.StallCount);
            w.WriteEndObject();

            w.WritePropertyName("events");
            w.WriteStartArray();
            foreach (var ev in events)
            {
                w.WriteStartObject();
                w.WriteNumber("tsUtcMs", ev.TimestampUtcMs);
                w.WriteNumber("elapsedSec", Math.Round(ev.ElapsedSec, 3));
                w.WriteString("category", ev.Category);
                w.WriteString("severity", ev.Severity);
                w.WriteString("title", ev.Title);
                w.WriteString("detail", ev.Detail);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WritePropertyName("samples");
            w.WriteStartArray();
            foreach (var s in samples)
            {
                w.WriteStartObject();
                w.WriteNumber("tsUtcMs", s.TimestampUtcMs);
                w.WriteNumber("elapsedSec", Math.Round(s.ElapsedSec, 3));
                w.WriteNumber("uiFps", Math.Round(s.UiFps, 2));
                w.WriteNumber("frameTimeMs", Math.Round(s.FrameTimeMs, 2));
                w.WriteNumber("frameTimeMaxMs", Math.Round(s.FrameTimeMaxMs, 2));
                w.WriteNumber("uiDispatchDelayMs", Math.Round(s.UiDispatchDelayMs, 2));
                w.WriteNumber("mouseMoveHz", Math.Round(s.MouseMoveHz, 1));
                w.WriteNumber("rawMouseHz", Math.Round(s.RawMouseHz, 1));
                w.WriteNumber("mouseMaxGapMs", Math.Round(s.MouseMaxGapMs, 2));
                w.WriteNumber("mouseHookAvgMs", Math.Round(s.MouseHookAvgMs, 3));
                w.WriteNumber("mouseHookMaxMs", Math.Round(s.MouseHookMaxMs, 3));
                w.WriteNumber("kbdHookAvgMs", Math.Round(s.KbdHookAvgMs, 3));
                w.WriteNumber("kbdHookMaxMs", Math.Round(s.KbdHookMaxMs, 3));
                w.WriteNumber("droppedFrames", s.DroppedFrames);
                w.WriteNumber("managedMb", Math.Round(s.ManagedMb, 2));
                w.WriteNumber("workingSetMb", Math.Round(s.WorkingSetMb, 1));
                w.WriteNumber("gc0", s.Gc0Delta);
                w.WriteNumber("gc1", s.Gc1Delta);
                w.WriteNumber("gc2", s.Gc2Delta);
                w.WriteString("hookState", s.HookState);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        File.Move(tmpPath, filePath, overwrite: true);
        return (samples.Length, events.Length);
    }

    public static (int SampleCount, int EventCount) ExportCsv(string filePath)
    {
        PerfSample[] samples;
        int eventCount;
        lock (_dataGate)
        {
            samples = _samples.ToArray();
            eventCount = _events.Count;
        }

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmpPath = filePath + ".tmp";
        var sb = new StringBuilder(samples.Length * 128 + 256);
        sb.AppendLine("TimestampUtcMs,ElapsedSec,UiFps,FrameTimeMs,FrameTimeMaxMs,UiDispatchDelayMs,MonitorRefreshHz,MouseMoveHz,RawMouseHz,MouseMaxGapMs,MouseHookAvgMs,MouseHookMaxMs,KbdHookAvgMs,KbdHookMaxMs,DroppedFrames,ManagedMb,WorkingSetMb,Gc0Delta,Gc1Delta,Gc2Delta,HookState");
        var ci = CultureInfo.InvariantCulture;
        foreach (var s in samples)
        {
            sb.Append(s.TimestampUtcMs).Append(',')
              .Append(s.ElapsedSec.ToString("F3", ci)).Append(',')
              .Append(s.UiFps.ToString("F2", ci)).Append(',')
              .Append(s.FrameTimeMs.ToString("F2", ci)).Append(',')
              .Append(s.FrameTimeMaxMs.ToString("F2", ci)).Append(',')
              .Append(s.UiDispatchDelayMs.ToString("F2", ci)).Append(',')
              .Append(s.MonitorRefreshHz.ToString("F1", ci)).Append(',')
              .Append(s.MouseMoveHz.ToString("F1", ci)).Append(',')
              .Append(s.RawMouseHz.ToString("F1", ci)).Append(',')
              .Append(s.MouseMaxGapMs.ToString("F2", ci)).Append(',')
              .Append(s.MouseHookAvgMs.ToString("F3", ci)).Append(',')
              .Append(s.MouseHookMaxMs.ToString("F3", ci)).Append(',')
              .Append(s.KbdHookAvgMs.ToString("F3", ci)).Append(',')
              .Append(s.KbdHookMaxMs.ToString("F3", ci)).Append(',')
              .Append(s.DroppedFrames).Append(',')
              .Append(s.ManagedMb.ToString("F2", ci)).Append(',')
              .Append(s.WorkingSetMb.ToString("F1", ci)).Append(',')
              .Append(s.Gc0Delta).Append(',')
              .Append(s.Gc1Delta).Append(',')
              .Append(s.Gc2Delta).Append(',')
              .Append('"').Append((s.HookState ?? "").Replace("\"", "\"\"")).Append('"')
              .AppendLine();
        }
        File.WriteAllText(tmpPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(tmpPath, filePath, overwrite: true);
        return (samples.Length, eventCount);
    }

    private static double QueryMonitorRefreshHz()
    {
        try
        {
            var info = new DWM_TIMING_INFO { cbSize = Marshal.SizeOf<DWM_TIMING_INFO>() };
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) == 0
                && info.rateRefresh.uiDenominator > 0 && info.rateRefresh.uiNumerator > 0)
            {
                double hz = (double)info.rateRefresh.uiNumerator / info.rateRefresh.uiDenominator;
                if (hz is >= 24.0 and <= 1000.0) return hz;
            }
        }
        catch { }
        return 60.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNSIGNED_RATIO
    {
        public uint uiNumerator;
        public uint uiDenominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_TIMING_INFO
    {
        public int cbSize;
        public UNSIGNED_RATIO rateRefresh;
        public ulong qpcRefreshPeriod;
        public UNSIGNED_RATIO rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DWM_TIMING_INFO pTimingInfo);
}
