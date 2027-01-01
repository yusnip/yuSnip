using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Core.Recording;

/// <summary>
/// macOS recording backend: ScreenCaptureKit-backed FFmpeg avfoundation capture of a physical-pixel
/// screen region, segmented for pause/resume and merged into a faststart MP4 on stop.
/// </summary>
public sealed class MacRecordingSession : IRecordingSession
{
    private readonly RecordingOptions _opt;
    private readonly QualityProfile _profile;

    private readonly object _stateLock = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly AutoResetEvent _wake = new(false);
    private readonly List<string> _segments = new();
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrLock = new();

    private Thread? _worker;
    private Process? _proc;
    private string _ffmpegExe = "";
    private string _sessionDir = "";
    private string _currentSegPath = "";
    private string _startError = "";
    private string _filterArgs = "";
    private int _audioDeviceIndex = -1;
    private bool _useSystemAudio;
    private bool _systemAudioActive;
    private string _currentFifoPath = "";
    private int _fifoSerial;
    private const int SystemAudioSampleRate = 48000;
    private const int SystemAudioChannels = 2;
    private const int StartReadyTimeoutMs = 9000;
    private const int WorkerJoinTimeoutMs = 15000;
    private const int AbortJoinTimeoutMs = 800;
    private readonly object _procLock = new();
    private volatile bool _recording, _paused, _wantPause, _stop, _abort;
    private volatile bool _stoppingSegment;
    private int _segmentIndex;
    private readonly Stopwatch _clock = new();
    private bool _disposed;
    private int _elapsed100ns;
    private int _lastProgressMs = -1000;
    private bool _systemAudioDegraded;
    private bool _micAudioDegraded;

    public event Action<TimeSpan>? ProgressChanged;
    public event Action<bool>? PauseStateChanged;
    public event Action<DegradeReason, string?>? Degraded;
    public event Action<string, TimeSpan>? Completed;
    public event Action<string>? Failed;

    public bool IsRecording => _recording;
    public bool IsPaused => _paused;
    public RecordEngine Engine => RecordEngine.Ffmpeg;
    public string MasterMp4Path { get; private set; } = "";
    public (int W, int H) MasterSizePx { get; private set; }

    public MacRecordingSession(RecordingOptions options)
    {
        _opt = options ?? throw new ArgumentNullException(nameof(options));
        _profile = QualityProfiles.Get(options.EffectivePresetId);
    }

    public bool Start(out string? error)
    {
        if (_disposed) { error = "录制已取消"; return false; }
        if (_worker != null) { error = "录制已启动"; return false; }
        error = null;
        if (_opt.Region.Width < 2 || _opt.Region.Height < 2) { error = "录制区域太小"; return false; }

        if (MacNative.ysm_screen_capture_permission() == 0)
        {
            try { MacNative.ysm_request_screen_capture_permission(); } catch { }
            error = "需要屏幕录制权限：请在「系统设置 → 隐私与安全性 → 屏幕录制」中允许 yuSnip 后重试";
            return false;
        }

        string? exe = FfmpegLocator.TryFind(_opt.ManualFfmpegPath);
        if (exe == null) { error = FfmpegLocator.UnavailableMessage(_opt.ManualFfmpegPath); return false; }
        _ffmpegExe = exe;

        _abort = false;
        if (!PrepareGeometryAndDevices(out error)) return false;
        if (_abort || _disposed) { error = "录制已取消"; return false; }

        _sessionDir = TempSpace.CreateSessionDir();
        MasterMp4Path = Path.Combine(_sessionDir, "Rec_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".mp4");
        _segments.Clear();
        _segmentIndex = 0;
        _systemAudioActive = false;
        _currentFifoPath = "";
        _fifoSerial = 0;
        _systemAudioDegraded = false;
        _micAudioDegraded = false;
        _recording = _paused = _wantPause = _stop = false;
        _stoppingSegment = false;
        _clock.Reset();
        _lastProgressMs = -1000;
        _startError = "";
        _ready.Reset();
        _worker = new Thread(Worker) { IsBackground = true, Name = "yuSnip-MacRecording" };
        _worker.Start();
        if (!_ready.Wait(StartReadyTimeoutMs))
        {
            _abort = true;
            _stop = true;
            _wake.Set();
            KillCurrent();
            if (!_worker.Join(AbortJoinTimeoutMs))
                AppLogger.Warn("MacRecordingSession: startup timeout, worker still exiting");
            error = "macOS 录屏启动超时：FFmpeg 未能在限定时间内开始采集。请确认屏幕录制权限与 FFmpeg 可用后重试";
            AppLogger.Warn("MacRecordingSession: " + error);
            return false;
        }
        error = string.IsNullOrEmpty(_startError) ? null : _startError;
        if (error != null)
        {
            _abort = true;
            _stop = true;
            _wake.Set();
            KillCurrent();
        }
        return error == null;
    }

    private bool PrepareGeometryAndDevices(out string? error)
    {
        error = null;
        var region = _opt.Region;
        var monitors = MonitorHelper.GetMonitorRects();
        int centerX = region.X + region.Width / 2, centerY = region.Y + region.Height / 2;
        int displayOrdinal = 0;
        Rectangle monitor = Rectangle.Empty;
        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].Contains(centerX, centerY)) { displayOrdinal = i; monitor = monitors[i]; break; }
        }
        if (monitor.Width <= 0 || monitor.Height <= 0)
        {
            monitor = MonitorHelper.GetPrimaryMonitor();
            displayOrdinal = 0;
            if (monitor.Width <= 0 || monitor.Height <= 0)
            {
                error = "取不到录制区域的显示器信息";
                return false;
            }
        }

        int cropX = region.X - monitor.X;
        int cropY = region.Y - monitor.Y;
        int cropW = region.Width;
        int cropH = region.Height;
        if (cropX < 0) { cropW += cropX; cropX = 0; }
        if (cropY < 0) { cropH += cropY; cropY = 0; }
        cropW = Math.Min(cropW, monitor.Width - cropX);
        cropH = Math.Min(cropH, monitor.Height - cropY);
        cropX &= ~1; cropY &= ~1; cropW &= ~1; cropH &= ~1;
        if (cropW < 2) cropW = 2;
        if (cropH < 2) cropH = 2;

        var (targetW, targetH) = QualityProfiles.ScaledDims(_profile, cropW, cropH);
        MasterSizePx = (targetW, targetH);
        // format=yuv420p 统一为 limited-range 标准像素格式，避免输出 yuvj420p 导致部分播放器偏色。
        // 注意：输出端必须显式 -r <fps>（见 BuildSegmentArgs）。avfoundation 输入时基是 1000k，
        // 不指定输出 -r 时 ffmpeg 会把输出判成 1000k fps；码率模式下 x264 按 1000k fps 分配每帧
        // 预算，开头多帧被压成中性灰 128，画面质量也会异常（实测 400x300 前 9 帧全灰）。
        _filterArgs = $"setpts=PTS-STARTPTS,crop={cropW}:{cropH}:{cropX}:{cropY},scale={targetW}:{targetH}:flags=lanczos,format=yuv420p";
        AppLogger.Info($"MacRecordingSession: region={region} display={monitor} ordinal={displayOrdinal} crop={cropW}x{cropH}+{cropX}+{cropY} -> {targetW}x{targetH}@{_profile.Fps} audio={_opt.Audio}");

        if (!EnumerateAvfDevices(_ffmpegExe, displayOrdinal, out string? inputSpec, out error))
            return false;
        _avInputSpec = inputSpec!;
        return true;
    }

    private string _avInputSpec = "";

    private bool EnumerateAvfDevices(string ffmpeg, int displayOrdinal, out string? inputSpec, out string? error)
    {
        inputSpec = null; error = null;
        string screenArg = "";
        var audioDevices = new List<(int Index, string Name)>();
        bool probeOk = FfmpegProcess.RunProbe(ffmpeg,
                "-hide_banner -f avfoundation -list_devices true -i \"\"",
                out string output, 4000);
        if (!probeOk)
        {
            error = "FFmpeg 无法列出 avfoundation 录制设备（FFmpeg 未响应或缺少 avfoundation 支持）。请在「设置 → 依赖运行」下载内置 FFmpeg，或确认自定义 FFmpeg 含 avfoundation 且已授予屏幕录制权限";
            AppLogger.Warn($"MacRecordingSession: avfoundation device probe failed/timed out ffmpeg={ffmpeg}");
            return false;
        }
        {
            var screenMap = new Dictionary<int, int>();
            bool inAudio = false;
            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Contains("AVFoundation audio devices", StringComparison.OrdinalIgnoreCase)) { inAudio = true; continue; }
                if (line.Contains("AVFoundation video devices", StringComparison.OrdinalIgnoreCase)) { inAudio = false; continue; }
                var sm = Regex.Match(line, @"\[(\d+)\]\s+Capture screen\s+(\d+)", RegexOptions.IgnoreCase);
                if (sm.Success && int.TryParse(sm.Groups[1].Value, out int dev) && int.TryParse(sm.Groups[2].Value, out int ord))
                {
                    screenMap[ord] = dev;
                    continue;
                }
                if (inAudio)
                {
                    var am = Regex.Match(line, @"\[(\d+)\]\s+(.+)$");
                    if (am.Success && int.TryParse(am.Groups[1].Value, out int aidx))
                        audioDevices.Add((aidx, am.Groups[2].Value.Trim()));
                }
            }
            if (screenMap.TryGetValue(displayOrdinal, out int avScreen)) screenArg = avScreen.ToString(CultureInfo.InvariantCulture);
            else if (screenMap.Count > 0) screenArg = screenMap.OrderBy(k => k.Key).First().Value.ToString(CultureInfo.InvariantCulture);
        }
        if (string.IsNullOrEmpty(screenArg))
        {
            error = "FFmpeg avfoundation 找不到可录制的屏幕设备（请确认内置 FFmpeg 支持 avfoundation，并已在系统设置授予屏幕录制权限）";
            AppLogger.Warn("MacRecordingSession: no AVFoundation screen device. probe output=" + output.Replace('\n', ' ')[..Math.Min(output.Length, 1200)]);
            return false;
        }

        bool wantSystem = _opt.Audio is AudioLayout.SystemOnly or AudioLayout.Mixed or AudioLayout.Split;
        bool wantMic = _opt.Audio is AudioLayout.MicOnly or AudioLayout.Mixed or AudioLayout.Split;

        // ScreenCaptureKit 的系统音频采集 API（SCStreamOutputTypeAudio / capturesAudio 等）
        // 自 macOS 13.0 起才可用；macOS 12 只有屏幕采集。低版本保持可录画面/麦克风并提示降级。
        _useSystemAudio = false;
        if (wantSystem)
        {
            if (MacNative.IsSystemAudioAvailable)
            {
                _useSystemAudio = true;
            }
            else if (!_systemAudioDegraded)
            {
                _systemAudioDegraded = true;
                try
                {
                    Degraded?.Invoke(DegradeReason.SystemAudioLost,
                        "系统内录需要 macOS 13.0 或更高版本（ScreenCaptureKit 音频采集自 13.0 起提供），已改为仅录画面/麦克风");
                }
                catch { }
            }
        }

        int micIndex = -1;
        if (wantMic && audioDevices.Count > 0)
        {
            var preferred = audioDevices.FirstOrDefault(a =>
                a.Name.Contains("麦克风", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Contains("Microphone", StringComparison.OrdinalIgnoreCase) ||
                a.Name.Contains("Mic", StringComparison.OrdinalIgnoreCase));
            micIndex = preferred.Index >= 0 ? preferred.Index : audioDevices[0].Index;
        }
        else if (wantMic && !_micAudioDegraded)
        {
            _micAudioDegraded = true;
            try { Degraded?.Invoke(DegradeReason.MicLost, "未找到可用的麦克风，已改为仅录画面/系统声音"); } catch { }
        }
        _audioDeviceIndex = micIndex;
        inputSpec = screenArg + ":" + (micIndex >= 0 ? micIndex.ToString(CultureInfo.InvariantCulture) : "none");
        return true;
    }

    private void Worker()
    {
        bool initialized = false;
        try
        {
            if (!TryStartSegment(allowAudioFallback: true, out string err))
            {
                _startError = "macOS 录屏启动失败：" + err;
                return;
            }
            _recording = true;
            initialized = true;
            _clock.Start();
            _ready.Set();
            AppLogger.Info($"MacRecordingSession: recording started ffmpeg={_ffmpegExe} args={BuildSegmentArgs(_currentSegPath)}");

            while (!_stop)
            {
                if (_wantPause != _paused)
                {
                    if (_wantPause)
                    {
                        StopCurrentSegment();
                        _clock.Stop();
                        Interlocked.Exchange(ref _elapsed100ns, 0);
                        _paused = true;
                        try { PauseStateChanged?.Invoke(true); } catch { }
                        AppLogger.Info("MacRecordingSession: paused");
                    }
                    else
                    {
                        if (!TryStartSegment(allowAudioFallback: false, out string resumeErr))
                            throw new InvalidOperationException("恢复录制失败：" + resumeErr);
                        _paused = false;
                        _clock.Start();
                        try { PauseStateChanged?.Invoke(false); } catch { }
                        AppLogger.Info("MacRecordingSession: resumed");
                    }
                }

                var proc = GetProc();
                if (!_paused && proc != null && !_stoppingSegment && proc.HasExited)
                {
                    throw new InvalidOperationException("FFmpeg 录制进程意外退出：" + StderrTail());
                }

                int elapsedMs = (int)_clock.Elapsed.TotalMilliseconds;
                if (!_paused && elapsedMs - _lastProgressMs >= 250)
                {
                    _lastProgressMs = elapsedMs;
                    try { ProgressChanged?.Invoke(_clock.Elapsed); } catch { }
                }
                _wake.WaitOne(50);
            }

            if (_abort) return;
            _clock.Stop();
            StopCurrentSegment();

            var valid = _segments.Where(p => File.Exists(p) && new FileInfo(p).Length > 256).ToList();
            if (valid.Count == 0)
                throw new InvalidOperationException("没有生成任何有效的录制数据");

            string mergeErr = SegmentMerger.Merge(_ffmpegExe, valid, MasterMp4Path);
            if (!string.IsNullOrEmpty(mergeErr))
                throw new InvalidOperationException("合并录制分段失败：" + mergeErr);

            var info = ClipProbe.Probe(_ffmpegExe, MasterMp4Path);
            if (info != null && info.Width > 0 && info.Height > 0)
                MasterSizePx = (info.Width, info.Height);

            TimeSpan duration = _clock.Elapsed;
            if (info != null && info.Duration > 0.05) duration = TimeSpan.FromSeconds(info.Duration);
            _recording = false;
            _paused = false;
            Interlocked.Exchange(ref _elapsed100ns, 0);
            AppLogger.Info($"MacRecordingSession: completed path={MasterMp4Path} duration={duration.TotalSeconds:F2}s size={MasterSizePx.W}x{MasterSizePx.H}");
            try { Completed?.Invoke(MasterMp4Path, duration); } catch (Exception ex) { AppLogger.Warn("MacRecordingSession.Completed handler: " + ex.Message); }
        }
        catch (Exception ex)
        {
            try { KillCurrent(); } catch { }
            if (!initialized)
            {
                _startError = "macOS 录屏启动失败：" + ex.Message;
                AppLogger.Warn("MacRecordingSession start failed: " + ex.Message);
            }
            else if (!_abort)
            {
                AppLogger.Error("MacRecordingSession failed", ex);
                try { Failed?.Invoke("macOS 录屏失败：" + ex.Message); } catch { }
            }
        }
        finally
        {
            StopSystemAudio();
            _recording = false;
            _paused = false;
            _ready.Set();
            if (_abort || !initialized)
            {
                if (_sessionDir.Length > 0) TempSpace.DeleteNow(_sessionDir);
            }
        }
    }

    private string BuildSegmentArgs(string segPath)
    {
        bool sys = _systemAudioActive;
        bool mic = _audioDeviceIndex >= 0;
        bool mixed = sys && mic && _opt.Audio != AudioLayout.Split;
        bool split = sys && mic && _opt.Audio == AudioLayout.Split;

        var sb = new StringBuilder();
        sb.Append("-hide_banner -loglevel warning -y");
        sb.Append(" -f avfoundation");
        sb.Append(" -capture_cursor ").Append(_opt.DrawCursor ? "1" : "0");
        sb.Append(" -framerate ").Append(_profile.Fps.ToString(CultureInfo.InvariantCulture));
        sb.Append(" -i \"").Append(_avInputSpec).Append("\"");
        if (sys)
        {
            // 原始 float32 PCM FIFO：显式关探测，避免 ffmpeg 先攒数据造成起步延迟或空分段。
            sb.Append(" -thread_queue_size 512 -analyzeduration 0 -probesize 32");
            sb.Append(" -f f32le -ar ").Append(SystemAudioSampleRate).Append(" -ac ").Append(SystemAudioChannels);
            sb.Append(" -i \"").Append(_currentFifoPath).Append("\"");
        }

        if (mixed)
        {
            string micVol = Math.Clamp(_opt.MicVolume01, 0f, 1f).ToString("0.###", CultureInfo.InvariantCulture);
            sb.Append(" -filter_complex \"[0:v:0]").Append(_filterArgs).Append("[vout];");
            sb.Append("[0:a:0]volume=").Append(micVol).Append("[mic];");
            sb.Append("[1:a:0][mic]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0[aout]\"");
        }
        else
        {
            sb.Append(" -vf \"").Append(_filterArgs).Append("\"");
        }
        sb.Append(" -r ").Append(_profile.Fps.ToString(CultureInfo.InvariantCulture));
        sb.Append(" -c:v libx264 -preset fast -profile:v high -pix_fmt yuv420p");
        sb.Append(" -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709");
        sb.Append(' ').Append(_profile.BitrateArgs);
        sb.Append(" -g ").Append((_profile.Fps * 2).ToString(CultureInfo.InvariantCulture));

        if (!sys && !mic)
        {
            sb.Append(" -an");
        }
        else if (split)
        {
            // 与 Windows 分离双轨档一致：第 1 条系统声，第 2 条麦克风。
            sb.Append(" -map 0:v:0 -map 1:a:0 -map 0:a:0");
            sb.Append(" -c:a aac -b:a 192k -ar 48000 -ac 2");
        }
        else if (mixed)
        {
            sb.Append(" -map \"[vout]\" -map \"[aout]\"");
            sb.Append(" -c:a aac -b:a 192k -ar 48000 -ac 2");
        }
        else if (sys)
        {
            sb.Append(" -map 0:v:0 -map 1:a:0 -c:a aac -b:a 192k -ar 48000 -ac 2");
        }
        else
        {
            sb.Append(" -map 0:v:0 -map 0:a:0 -c:a aac -b:a 192k -ar 48000 -ac 2");
        }
        // mixed 情况下视频映射由上方 -map "[vout]" 给出；其他情况显式 map 0:v:0。
        // 但 non-split/non-mixed/non-sys/non-mic 时给 -an 无需 map。
        sb.Append(" -f mpegts \"").Append(segPath).Append('"');
        return sb.ToString();
    }

    private bool TryStartSegment(bool allowAudioFallback, out string error)
    {
        error = "";
        string segPath = Path.Combine(_sessionDir, $"Seg_{_segmentIndex:D4}.ts");
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (_abort) { error = "录制已取消"; return false; }
            string fifoPath = "";
            StopSystemAudio();
            if (_useSystemAudio)
            {
                fifoPath = Path.Combine(_sessionDir, $"Sys_{_segmentIndex:D4}_{_fifoSerial++}.fifo");
                if (MacNative.TryStartSystemAudio(fifoPath, SystemAudioSampleRate, SystemAudioChannels, out string sysErr))
                {
                    _currentFifoPath = fifoPath;
                    _systemAudioActive = true;
                }
                else
                {
                    AppLogger.Warn("MacRecordingSession: system audio start failed: " + sysErr);
                    _useSystemAudio = false;
                    _systemAudioActive = false;
                    if (!_systemAudioDegraded)
                    {
                        _systemAudioDegraded = true;
                        try { Degraded?.Invoke(DegradeReason.SystemAudioLost, "系统声音采集不可用：" + sysErr); } catch { }
                    }
                }
            }

            lock (_stderrLock) _stderr.Clear();
            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegExe,
                Arguments = BuildSegmentArgs(segPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
            };
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (_stderrLock)
                {
                    _stderr.AppendLine(e.Data);
                    if (_stderr.Length > 12000) _stderr.Remove(0, _stderr.Length - 12000);
                }
            };
            try
            {
                if (!proc.Start())
                {
                    error = "ffmpeg 启动失败";
                    proc.Dispose();
                    StopSystemAudio();
                    return false;
                }
                proc.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                error = "ffmpeg 启动异常：" + ex.Message;
                try { proc.Dispose(); } catch { }
                StopSystemAudio();
                return false;
            }
            SetProc(proc);
            _stoppingSegment = false;
            bool hadSys = _systemAudioActive;
            // avfoundation startup takes ~200-500ms; wait a moment to catch immediate failures.
            bool exited = proc.WaitForExit(650);
            if (_abort)
            {
                string abortedErr = "录制已取消";
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.Dispose(); } catch { }
                ClearProc(proc);
                StopSystemAudio();
                error = abortedErr;
                return false;
            }
            if (exited)
            {
                string stderr = StderrTail();
                AppLogger.Warn($"MacRecordingSession: ffmpeg exited during startup attempt={attempt} code={(proc.HasExited ? proc.ExitCode.ToString(CultureInfo.InvariantCulture) : "?")} stderr={stderr}");
                try { proc.Dispose(); } catch { }
                ClearProc(proc);
                StopSystemAudio();
                if (allowAudioFallback && _audioDeviceIndex >= 0)
                {
                    AppLogger.Warn("MacRecordingSession: mic/audio capture failed, retrying without mic: " + stderr);
                    _audioDeviceIndex = -1;
                    if (!_micAudioDegraded)
                    {
                        _micAudioDegraded = true;
                        try { Degraded?.Invoke(DegradeReason.MicLost, "麦克风不可用，已改录画面/系统声音"); } catch { }
                    }
                    continue;
                }
                if (allowAudioFallback && hadSys)
                {
                    AppLogger.Warn("MacRecordingSession: system audio capture failed, retrying without system audio: " + stderr);
                    _useSystemAudio = false;
                    if (!_systemAudioDegraded)
                    {
                        _systemAudioDegraded = true;
                        try { Degraded?.Invoke(DegradeReason.SystemAudioLost, "系统声音采集不可用，已降级为无声/仅麦克风录制"); } catch { }
                    }
                    continue;
                }
                error = string.IsNullOrWhiteSpace(stderr) ? "ffmpeg 进程提前退出" : stderr;
                return false;
            }
            _segmentIndex++;
            _currentSegPath = segPath;
            _segments.Add(segPath);
            return true;
        }
        error = "ffmpeg 录制分段启动失败";
        return false;
    }

    private void StopSystemAudio()
    {
        try { MacNative.ysm_system_audio_stop(); } catch { }
        if (_systemAudioActive)
        {
            try
            {
                ulong bytes = MacNative.ysm_system_audio_bytes_written();
                ulong frames = MacNative.ysm_system_audio_frames_captured();
                ulong overruns = MacNative.ysm_system_audio_overruns();
                AppLogger.Info($"MacRecordingSession: system audio stopped bytes={bytes} frames={frames} overruns={overruns}");
            }
            catch { }
        }
        _systemAudioActive = false;
        if (_currentFifoPath.Length > 0)
        {
            try { File.Delete(_currentFifoPath); } catch { }
            _currentFifoPath = "";
        }
    }

    private string StderrTail()
    {
        lock (_stderrLock) return _stderr.ToString().Trim();
    }

    private Process? GetProc()
    {
        lock (_procLock) return _proc;
    }

    private void SetProc(Process proc)
    {
        lock (_procLock) _proc = proc;
    }

    private void ClearProc(Process proc)
    {
        lock (_procLock) { if (ReferenceEquals(_proc, proc)) _proc = null; }
    }

    private void StopCurrentSegment()
    {
        var proc = GetProc();
        if (proc == null) return;
        _stoppingSegment = true;
        try
        {
            try { if (!proc.HasExited) { proc.StandardInput.WriteLine("q"); proc.StandardInput.Close(); } } catch { }
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(400); } catch { }
            }
        }
        catch { }
        finally
        {
            ClearProc(proc);
            try { proc.Dispose(); } catch { }
            _stoppingSegment = false;
            StopSystemAudio();
        }
        try
        {
            if (_currentSegPath.Length > 0)
            {
                if (!File.Exists(_currentSegPath) || new FileInfo(_currentSegPath).Length <= 256)
                {
                    _segments.Remove(_currentSegPath);
                    try { File.Delete(_currentSegPath); } catch { }
                }
            }
        }
        catch { }
        _currentSegPath = "";
    }

    private void KillCurrent(bool includeAudio = true)
    {
        Process? proc;
        lock (_procLock) { proc = _proc; _proc = null; }
        if (proc != null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(300); } catch { }
            try { proc.Dispose(); } catch { }
        }
        if (includeAudio) StopSystemAudio();
    }

    public TimeSpan Elapsed()
    {
        lock (_stateLock) return _clock.Elapsed;
    }

    public void Pause()
    {
        if (!_recording || _paused) return;
        _wantPause = true;
        _wake.Set();
    }

    public void Resume()
    {
        if (!_recording || !_paused) return;
        _wantPause = false;
        _wake.Set();
    }

    public void AutoPause()
    {
        if (_recording && !_wantPause)
        {
            try { Degraded?.Invoke(DegradeReason.ScreenLocked, "检测到锁屏，已自动暂停"); } catch { }
            Pause();
        }
    }

    public void Stop()
    {
        _stop = true;
        _wake.Set();
        if (Thread.CurrentThread != _worker)
        {
            var w = _worker;
            if (w != null && w.IsAlive && !w.Join(WorkerJoinTimeoutMs))
                AppLogger.Warn("MacRecordingSession: stop wait timed out; worker continues in background");
        }
    }

    public void Abort()
    {
        _abort = true;
        _stop = true;
        _wake.Set();
        KillCurrent(includeAudio: false);
        // Native system-audio stop can wait a few seconds for ScreenCaptureKit; never run that on the UI thread.
        if (_worker != null && Thread.CurrentThread == _worker)
        {
            // worker's finally block will stop audio
        }
        else
        {
            ThreadPool.QueueUserWorkItem(_ => { try { MacNative.ysm_system_audio_stop(); } catch { } });
            var w = _worker;
            if (w != null && w.IsAlive && !w.Join(AbortJoinTimeoutMs))
                AppLogger.Warn("MacRecordingSession: abort wait timed out; worker continues in background");
        }
        if (_sessionDir.Length > 0 && (_worker == null || !_worker.IsAlive))
        {
            try { TempSpace.DeleteNow(_sessionDir); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_recording) Abort();
        else
        {
            _stop = true;
            _wake.Set();
            if (Thread.CurrentThread != _worker)
            {
                var w = _worker;
                if (w != null && w.IsAlive && !w.Join(AbortJoinTimeoutMs))
                {
                    _abort = true;
                    _wake.Set();
                    KillCurrent(includeAudio: false);
                    ThreadPool.QueueUserWorkItem(_ => { try { MacNative.ysm_system_audio_stop(); } catch { } });
                    w.Join(300);
                }
            }
        }
        if (_worker == null || !_worker.IsAlive)
        {
            try { _ready.Dispose(); } catch { }
            try { _wake.Dispose(); } catch { }
        }
    }
}
