#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ScreenCaptureTool.Core.Deps;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 腾讯混元 Hy-MT3 1.8B (1.25-bit TQ2_0) 独立子进程 Worker。
/// 通过原生 llama-server.exe 隔离运行，绑定 Windows Job Object（主进程退出自动清理），
/// 支持 OCR 阶段并发预拉起（~0.53s 隐藏在 OCR 时间内）与空闲超时自动退出（彻底归零内存占用）。
/// </summary>
public sealed class LocalMtProWorker : IDisposable
{
    public static LocalMtProWorker Instance { get; } = new();

    public const string ModelFileName = "Hy-MT3-1.8B-1.25bit-TQ2_0.gguf";
    public const string ServerExeName = "llama-server.exe";
    private const string Sentinel = "<<<END>>>";
    private const int ParallelSlots = 4;

    private static readonly HttpClient LocalHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private Process? _process;
    private IntPtr _jobHandle = IntPtr.Zero;
    private int _port;
    private bool _ready;
    private int _activeRequests;
    private int _lastIdleMinutes = 2;
    private Timer? _idleTimer;
    private bool _disposed;

    private LocalMtProWorker() { }

    public bool IsModelAvailable => GetRuntimePaths() != null;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _process != null && !_process.HasExited;
        }
    }

    public static (string ServerExe, string ModelPath, string WorkDir)? GetRuntimePaths()
    {
        try
        {
            string? exe = DependencyManager.FilePath(DepIds.MtPro, ServerExeName);
            string? model = DependencyManager.FilePath(DepIds.MtPro, ModelFileName);
            if (!string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(model)
                && File.Exists(exe) && File.Exists(model))
            {
                return (exe, model, Path.GetDirectoryName(exe)!);
            }

            string fallback = Path.Combine(AppSettings.SettingsDirectory, "mt-pro");
            string fExe = Path.Combine(fallback, ServerExeName);
            string fModel = Path.Combine(fallback, ModelFileName);
            if (File.Exists(fExe) && File.Exists(fModel))
            {
                return (fExe, fModel, fallback);
            }
        }
        catch { }
        return null;
    }

    /// <summary>在 OCR 开始时异步预拉起子进程，把 ~0.53s 启动延迟完全重叠隐藏在 OCR 期间。</summary>
    public void PrewarmAsync(int idleMinutes, CancellationToken ct = default)
    {
        if (!IsModelAvailable || IsRunning || _disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                UpdateIdleMinutes(idleMinutes);
                await EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false);
                ScheduleIdleStopIfIdle();
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[本地翻译·混元] 预拉起跳过：{ex.Message}");
            }
        });
    }

    /// <summary>立即停止独立子进程并归还全部内存（卸载组件、空闲超时或退出时调用）。</summary>
    public void Stop()
    {
        Process? procToKill;
        IntPtr jobToClose;
        lock (_stateLock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            procToKill = _process;
            _process = null;
            _port = 0;
            _ready = false;
            jobToClose = _jobHandle;
            _jobHandle = IntPtr.Zero;
        }

        if (procToKill != null)
        {
            try
            {
                if (!procToKill.HasExited)
                {
                    procToKill.Kill(entireProcessTree: true);
                    procToKill.WaitForExit(3000);
                }
                AppLogger.Info("[本地翻译·混元] 独立子进程已退出，内存已释放");
            }
            catch { }
            finally
            {
                try { procToKill.Dispose(); } catch { }
            }
        }

        if (jobToClose != IntPtr.Zero)
        {
            try { CloseHandle(jobToClose); } catch { }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
        _startGate.Dispose();
    }

    public async Task<TextTranslationResult> TranslateTextAsync(
        string text, string sourceLang, string targetLang, int idleMinutes, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return TextTranslationResult.Ok(string.Empty);
        if (!IsModelAvailable)
            return TextTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地高精翻译包（混元 Hy-MT3）");

        UpdateIdleMinutes(idleMinutes);
        EnterRequest();
        try
        {
            int port = await EnsureStartedAsync(ct).ConfigureAwait(false);
            string tgtName = MapLangNameZh(targetLang);
            string prompt = $"将以下文本准确翻译为{tgtName}，注意只需要输出翻译后的结果，不要额外解释：\n\n{text}";
            int maxTokens = Math.Clamp((int)(text.Length * 1.8) + 64, 128, 2048);

            var (ok, content, err) = await SendChatAsync(port, prompt, maxTokens, stop: null, ct).ConfigureAwait(false);
            if (!ok) return TextTranslationResult.Fail("LOCAL_MT_ERROR", err ?? "本地高精模型推理失败");
            return TextTranslationResult.Ok(content.Trim(), sourceLang);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[本地翻译·混元] 文本翻译异常：{ex.Message}");
            return TextTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
        }
        finally
        {
            ExitRequest();
        }
    }

    /// <summary>单段超长文本真 SSE 流式输出（llama-server stream: true，逐字推送 delta）。</summary>
    public async Task<TextTranslationResult> TranslateTextStreamAsync(
        string text, string sourceLang, string targetLang, int idleMinutes,
        Action<string> onDelta, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return TextTranslationResult.Ok(string.Empty);
        if (!IsModelAvailable)
            return TextTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地高精翻译包（混元 Hy-MT3）");

        UpdateIdleMinutes(idleMinutes);
        EnterRequest();
        try
        {
            int port = await EnsureStartedAsync(ct).ConfigureAwait(false);
            string tgtName = MapLangNameZh(targetLang);
            string prompt = $"将以下文本准确翻译为{tgtName}，注意只需要输出翻译后的结果，不要额外解释：\n\n{text}";
            int maxTokens = Math.Clamp((int)(text.Length * 1.8) + 64, 128, 2048);

            byte[] body;
            using (var ms = new MemoryStream())
            {
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteStartArray("messages");
                    w.WriteStartObject();
                    w.WriteString("role", "user");
                    w.WriteString("content", prompt);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteNumber("temperature", 0.0);
                    w.WriteNumber("max_tokens", maxTokens);
                    w.WriteNumber("repeat_penalty", 1.05);
                    w.WriteBoolean("cache_prompt", true);
                    w.WriteBoolean("stream", true);
                    w.WriteEndObject();
                }
                body = ms.ToArray();
            }

            const int maxAttempts = 12;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
                {
                    Content = new ByteArrayContent(body),
                };
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

                using var resp = await LocalHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < maxAttempts)
                {
                    if (attempt == 1)
                        AppLogger.Warn($"[本地翻译·混元] SSE 收到 HTTP 503，等待子进程就绪后重试 端口={port}");
                    await Task.Delay(Math.Min(150 * attempt, 500), ct).ConfigureAwait(false);
                    continue;
                }
                if (!resp.IsSuccessStatusCode)
                    return TextTranslationResult.Fail("LOCAL_MT_ERROR", $"HTTP {(int)resp.StatusCode}");

                var sb = new StringBuilder();
                using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    string payload = line.AsSpan(5).Trim().ToString();
                    if (payload.Length == 0 || string.Equals(payload, "[DONE]", StringComparison.Ordinal)) break;

                    try
                    {
                        using var doc = JsonDocument.Parse(payload);
                        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                            continue;
                        var first = choices[0];
                        if (first.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var cElem))
                        {
                            string? piece = cElem.GetString();
                            if (!string.IsNullOrEmpty(piece))
                            {
                                sb.Append(piece);
                                onDelta(piece);
                            }
                        }
                    }
                    catch { }
                }

                return TextTranslationResult.Ok(sb.ToString().Trim(), sourceLang);
            }

            return TextTranslationResult.Fail("LOCAL_MT_ERROR", "HTTP 503");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[本地翻译·混元] SSE 流式翻译异常：{ex.Message}");
            return TextTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
        }
        finally
        {
            ExitRequest();
        }
    }

    public async Task<TextSegmentsTranslationResult> TranslateBatchAsync(
        IReadOnlyList<string> segments, string sourceLang, string targetLang, int idleMinutes, CancellationToken ct = default,
        Action<int, string>? onUnitCompleted = null)
    {
        if (segments.Count == 0)
            return new() { Success = true, Translations = Array.Empty<string>() };
        if (!IsModelAvailable)
            return TextSegmentsTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地高精翻译包（混元 Hy-MT3）");

        UpdateIdleMinutes(idleMinutes);
        EnterRequest();
        try
        {
            int port = await EnsureStartedAsync(ct).ConfigureAwait(false);
            string tgtName = MapLangNameZh(targetLang);

            if (segments.Count < 8 && !segments.Any(s => s.Length > 45))
            {
                var single = await TranslateChunkWithFallbackAsync(port, segments, tgtName, ct).ConfigureAwait(false);
                if (single.Success && onUnitCompleted != null)
                {
                    for (int k = 0; k < single.Translations.Count; k++)
                        onUnitCompleted(k, single.Translations[k]);
                }
                return single;
            }

            // 含中长句/印刷行（>45字）时：按 4 槽并发逐条翻译，彻底避免半截断句进 batchPrompt 触发递归二分风暴
            if (segments.Any(s => s.Length > 45))
            {
                var paraOut = new string[segments.Count];
                using var sem = new SemaphoreSlim(ParallelSlots, ParallelSlots);
                var paraTasks = segments.Select(async (seg, idx) =>
                {
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var r = await TranslateChunkWithFallbackAsync(port, new[] { seg }, tgtName, ct).ConfigureAwait(false);
                        if (r.Success && r.Translations.Count > 0)
                        {
                            paraOut[idx] = r.Translations[0];
                            onUnitCompleted?.Invoke(idx, r.Translations[0]);
                        }
                        return r;
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToArray();
                var paraResults = await Task.WhenAll(paraTasks).ConfigureAwait(false);

                foreach (var r in paraResults)
                {
                    if (!r.Success) return r;
                }
                return new() { Success = true, Translations = paraOut };
            }

            // 短条目（UI 标签）：按每批 4–6 条拆小批，吃满 llama-server -np 4 连续批处理，每批完即回调
            var indexedSlices = new List<(int Start, IReadOnlyList<string> Items)>();
            int batchSize = Math.Clamp((segments.Count + ParallelSlots - 1) / ParallelSlots, 4, 6);
            for (int pos = 0; pos < segments.Count; pos += batchSize)
            {
                int sz = Math.Min(batchSize, segments.Count - pos);
                var ch = new List<string>(sz);
                for (int j = 0; j < sz; j++) ch.Add(segments[pos + j]);
                indexedSlices.Add((pos, ch));
            }

            var merged = new string[segments.Count];
            using var gate = new SemaphoreSlim(ParallelSlots, ParallelSlots);
            var tasks = indexedSlices.Select(async slice =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var r = await TranslateChunkWithFallbackAsync(port, slice.Items, tgtName, ct).ConfigureAwait(false);
                    if (r.Success)
                    {
                        for (int k = 0; k < r.Translations.Count; k++)
                        {
                            merged[slice.Start + k] = r.Translations[k];
                            onUnitCompleted?.Invoke(slice.Start + k, r.Translations[k]);
                        }
                    }
                    return r;
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);

            foreach (var r in results)
            {
                if (!r.Success) return r;
            }
            return new() { Success = true, Translations = merged };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[本地翻译·混元] 批量翻译异常：{ex.Message}");
            return TextSegmentsTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
        }
        finally
        {
            ExitRequest();
        }
    }

    private async Task<TextSegmentsTranslationResult> TranslateChunkWithFallbackAsync(
        int port, IReadOnlyList<string> chunk, string tgtName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (chunk.Count == 0)
            return new() { Success = true, Translations = Array.Empty<string>() };

        if (chunk.Count == 1)
        {
            string prompt = $"将以下文本准确翻译为{tgtName}，注意只需要输出翻译后的结果，不要额外解释：\n\n{chunk[0]}";
            int maxTok = Math.Clamp((int)(chunk[0].Length * 1.5) + 48, 64, 1536);
            var (ok, content, err) = await SendChatAsync(port, prompt, maxTok, stop: null, ct).ConfigureAwait(false);
            if (!ok) return TextSegmentsTranslationResult.Fail("LOCAL_MT_ERROR", err ?? "本地推理失败");
            string clean = content.Replace("\r", "").Trim();
            if (string.IsNullOrEmpty(clean)) clean = chunk[0];
            return new() { Success = true, Translations = new[] { clean } };
        }

        string joined = string.Join('\n', chunk);
        if (chunk.Count > 1 && joined.Length > 900)
        {
            int half = chunk.Count / 2;
            var leftPart = new List<string>(half);
            var rightPart = new List<string>(chunk.Count - half);
            for (int i = 0; i < half; i++) leftPart.Add(chunk[i]);
            for (int i = half; i < chunk.Count; i++) rightPart.Add(chunk[i]);

            var lp = await TranslateChunkWithFallbackAsync(port, leftPart, tgtName, ct).ConfigureAwait(false);
            if (!lp.Success) return lp;
            var rp = await TranslateChunkWithFallbackAsync(port, rightPart, tgtName, ct).ConfigureAwait(false);
            if (!rp.Success) return rp;

            var joinedMerged = new List<string>(chunk.Count);
            joinedMerged.AddRange(lp.Translations);
            joinedMerged.AddRange(rp.Translations);
            return new() { Success = true, Translations = joinedMerged };
        }

        string batchPrompt =
            $"请将以下每行文本逐行准确翻译为{tgtName}，严格保持相同行数（共 {chunk.Count} 行），" +
            $"每行只输出译文，译文结束后另起一行输出 {Sentinel}，不要额外解释：\n\n" +
            joined + $"\n{Sentinel}";
        int estMaxTokens = Math.Clamp((int)(joined.Length * 1.4) + chunk.Count * 8 + 48, 160, 768);

        var (bOk, bContent, bErr) = await SendChatAsync(port, batchPrompt, estMaxTokens, new[] { Sentinel }, ct).ConfigureAwait(false);
        if (!bOk) return TextSegmentsTranslationResult.Fail("LOCAL_MT_ERROR", bErr ?? "本地批量推理失败");

        var lines = bContent.Replace("\r", "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !string.Equals(l, Sentinel, StringComparison.Ordinal))
            .ToList();

        if (lines.Count == chunk.Count)
            return new() { Success = true, Translations = lines };

        // 行数不齐时二分拆分递归兜底（不走逐条串行）
        int mid = chunk.Count / 2;
        var left = new List<string>(mid);
        var right = new List<string>(chunk.Count - mid);
        for (int i = 0; i < mid; i++) left.Add(chunk[i]);
        for (int i = mid; i < chunk.Count; i++) right.Add(chunk[i]);

        var lr = await TranslateChunkWithFallbackAsync(port, left, tgtName, ct).ConfigureAwait(false);
        if (!lr.Success) return lr;
        var rr = await TranslateChunkWithFallbackAsync(port, right, tgtName, ct).ConfigureAwait(false);
        if (!rr.Success) return rr;

        var merged = new List<string>(chunk.Count);
        merged.AddRange(lr.Translations);
        merged.AddRange(rr.Translations);
        return new() { Success = true, Translations = merged };
    }

    private async Task<int> EnsureStartedAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_ready && _process != null && !_process.HasExited && _port > 0)
                return _port;
        }

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_ready && _process != null && !_process.HasExited && _port > 0)
                    return _port;
            }

            var paths = GetRuntimePaths()
                ?? throw new InvalidOperationException("尚未下载本地高精翻译包（混元 Hy-MT3）");

            int port = GetFreeLoopbackPort();
            int threads = Math.Clamp(Environment.ProcessorCount >= 16 ? Environment.ProcessorCount / 3 : Environment.ProcessorCount / 2, 4, 8);
            string args = $"-m \"{paths.ModelPath}\" -ngl 0 -t {threads} -c 2048 -np {ParallelSlots} --host 127.0.0.1 --port {port} --jinja";

            var psi = new ProcessStartInfo
            {
                FileName = paths.ServerExe,
                Arguments = args,
                WorkingDirectory = paths.WorkDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
            };

            var sw = Stopwatch.StartNew();
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本地翻译引擎进程");
            IntPtr job = AttachKillOnCloseJob(proc);

            lock (_stateLock)
            {
                _process = proc;
                _port = port;
                _ready = false;
                _jobHandle = job;
            }

            // 等待 /health 就绪（热启动约 0.53s）
            string healthUrl = $"http://127.0.0.1:{port}/health";
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    string errTail = "";
                    try { errTail = proc.StandardError.ReadToEnd(); } catch { }
                    if (errTail.Length > 300) errTail = errTail[^300..];
                    Stop();
                    throw new InvalidOperationException($"本地翻译引擎启动失败：{errTail}");
                }
                try
                {
                    using var resp = await LocalHttp.GetAsync(healthUrl, ct).ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.OK)
                    {
                        lock (_stateLock)
                        {
                            if (ReferenceEquals(_process, proc))
                                _ready = true;
                        }
                        sw.Stop();
                        AppLogger.Info($"[本地翻译·混元] 独立子进程就绪 端口={port} 线程={threads} 耗时={sw.ElapsedMilliseconds}ms");
                        return port;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                await Task.Delay(80, ct).ConfigureAwait(false);
            }

            Stop();
            throw new TimeoutException("本地翻译引擎启动超时");
        }
        finally
        {
            _startGate.Release();
        }
    }

    private static async Task<(bool Ok, string Content, string? Error)> SendChatAsync(
        int port, string prompt, int maxTokens, string[]? stop, CancellationToken ct)
    {
        byte[] body;
        using (var ms = new MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartArray("messages");
                w.WriteStartObject();
                w.WriteString("role", "user");
                w.WriteString("content", prompt);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteNumber("temperature", 0.0);
                w.WriteNumber("max_tokens", maxTokens);
                w.WriteNumber("repeat_penalty", 1.05);
                w.WriteBoolean("cache_prompt", true);
                if (stop != null && stop.Length > 0)
                {
                    w.WriteStartArray("stop");
                    foreach (var s in stop) w.WriteStringValue(s);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            body = ms.ToArray();
        }

        const int maxAttempts = 12;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
            {
                Content = new ByteArrayContent(body),
            };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

            using var resp = await LocalHttp.SendAsync(req, ct).ConfigureAwait(false);
            string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < maxAttempts)
            {
                if (attempt == 1)
                    AppLogger.Warn($"[本地翻译·混元] 收到 HTTP 503，等待子进程就绪后重试 端口={port}");
                await Task.Delay(Math.Min(150 * attempt, 500), ct).ConfigureAwait(false);
                continue;
            }
            if (!resp.IsSuccessStatusCode)
                return (false, "", $"HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return (false, "", "本地引擎未返回结果");

            string content = choices[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return (true, content, null);
        }

        return (false, "", "HTTP 503");
    }

    private void UpdateIdleMinutes(int idleMinutes)
    {
        lock (_stateLock)
            _lastIdleMinutes = Math.Clamp(idleMinutes, 0, 60);
    }

    private void EnterRequest()
    {
        lock (_stateLock)
        {
            _activeRequests++;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private void ExitRequest()
    {
        bool stopNow = false;
        lock (_stateLock)
        {
            if (_activeRequests > 0) _activeRequests--;
            if (_activeRequests == 0)
            {
                if (_lastIdleMinutes <= 0)
                    stopNow = true;
                else
                    ArmIdleTimerLocked(_lastIdleMinutes);
            }
        }
        if (stopNow) Stop();
    }

    private void ScheduleIdleStopIfIdle()
    {
        lock (_stateLock)
        {
            if (_activeRequests == 0 && _process != null && !_process.HasExited)
            {
                int mins = Math.Max(1, _lastIdleMinutes); // 预拉起后至少保活 1 分钟等 OCR 完毕
                ArmIdleTimerLocked(mins);
            }
        }
    }

    private void ArmIdleTimerLocked(int minutes)
    {
        _idleTimer?.Dispose();
        _idleTimer = new Timer(_ =>
        {
            bool shouldStop;
            lock (_stateLock)
                shouldStop = _activeRequests == 0 && _process != null && !_process.HasExited;
            if (shouldStop) Stop();
        }, null, TimeSpan.FromMinutes(minutes), Timeout.InfiniteTimeSpan);
    }

    private static List<IReadOnlyList<string>> SplitBalanced(IReadOnlyList<string> items, int chunkCount)
    {
        var result = new List<IReadOnlyList<string>>(chunkCount);
        int q = items.Count / chunkCount;
        int r = items.Count % chunkCount;
        int idx = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            int sz = q + (i < r ? 1 : 0);
            var ch = new List<string>(sz);
            for (int j = 0; j < sz; j++) ch.Add(items[idx++]);
            result.Add(ch);
        }
        return result;
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string MapLangNameZh(string internalCode) => internalCode.ToLowerInvariant() switch
    {
        "zh" or "zh-cn" or "zh-chs" => "中文",
        "cht" or "zh-tw" or "zh-hant" => "繁体中文",
        "en" => "英语",
        "ja" or "jp" => "日语",
        "ko" or "kor" => "韩语",
        "fr" or "fra" => "法语",
        "de" => "德语",
        "es" or "spa" => "西班牙语",
        "pt" => "葡萄牙语",
        "it" => "意大利语",
        "ru" => "俄语",
        "ar" or "ara" => "阿拉伯语",
        "th" => "泰语",
        "vi" or "vie" => "越南语",
        "id" => "印尼语",
        "ms" => "马来语",
        "nl" => "荷兰语",
        "pl" => "波兰语",
        "tr" => "土耳其语",
        _ => "中文",
    };

    // ── Windows Job Object：确保主进程意外崩溃/关闭时子进程同步回收 ──

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static IntPtr AttachKillOnCloseJob(Process proc)
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                },
            };
            int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)len))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally { Marshal.FreeHGlobal(ptr); }

            if (!AssignProcessToJobObject(job, proc.Handle))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
            return job;
        }
        catch
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }
    }
}
