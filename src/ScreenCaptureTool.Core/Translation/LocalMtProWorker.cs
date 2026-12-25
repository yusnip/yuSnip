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
    private int _lastIdleMinutes = 3;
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
            var (ok, content, err) = await TranslateSingleLineAsync(port, text, tgtName, targetLang, ct).ConfigureAwait(false);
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
                var single = await TranslateChunkWithFallbackAsync(port, segments, tgtName, targetLang, ct).ConfigureAwait(false);
                if (single.Success && onUnitCompleted != null)
                {
                    for (int k = 0; k < single.Translations.Count; k++)
                        onUnitCompleted(k, single.Translations[k]);
                }
                return single;
            }

            // 智能长短混合分流：
            // 长句（>45字）单独 1 条一单位，避免半截断句进 batchPrompt 触发递归二分风暴；
            // 短条目（≤45字）打包为每批 4–6 条（均衡切分），吃满 llama-server -np 4 连续批处理。
            // 所有单位按“长句优先”共用同一个并发闸门，每完成一项即回调原索引。
            var longUnits = new List<int[]>();
            var shortIndices = new List<int>();
            for (int i = 0; i < segments.Count; i++)
            {
                if (segments[i].Length > 45)
                    longUnits.Add(new[] { i });
                else
                    shortIndices.Add(i);
            }

            var units = new List<int[]>(longUnits.Count + 4);
            units.AddRange(longUnits);

            if (shortIndices.Count > 0)
            {
                int unitCount = Math.Max(1, (shortIndices.Count + 5) / 6);
                int batchSize = (shortIndices.Count + unitCount - 1) / unitCount;
                for (int pos = 0; pos < shortIndices.Count; pos += batchSize)
                {
                    int sz = Math.Min(batchSize, shortIndices.Count - pos);
                    var idxs = new int[sz];
                    for (int j = 0; j < sz; j++) idxs[j] = shortIndices[pos + j];
                    units.Add(idxs);
                }
            }

            var merged = new string[segments.Count];
            using var gate = new SemaphoreSlim(ParallelSlots, ParallelSlots);
            var tasks = units.Select(async idxs =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var items = new string[idxs.Length];
                    for (int j = 0; j < idxs.Length; j++) items[j] = segments[idxs[j]];
                    var r = await TranslateChunkWithFallbackAsync(port, items, tgtName, targetLang, ct).ConfigureAwait(false);
                    if (r.Success)
                    {
                        for (int k = 0; k < r.Translations.Count && k < idxs.Length; k++)
                        {
                            merged[idxs[k]] = r.Translations[k];
                            onUnitCompleted?.Invoke(idxs[k], r.Translations[k]);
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

    private static async Task<(bool Ok, string Content, string? Error)> TranslateSingleLineAsync(
        int port, string text, string tgtName, string targetLang, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            return (true, string.Empty, null);

        string prompt = $"将以下文本准确翻译为{tgtName}，注意只需要输出翻译后的结果，不要额外解释：\n\n{text}";
        int maxTok = Math.Clamp((int)(text.Length * 1.8) + 64, 128, 2048);
        var (ok, content, err) = await SendChatAsync(port, prompt, maxTok, stop: null, ct).ConfigureAwait(false);
        if (!ok) return (false, string.Empty, err);

        string clean = content.Replace("\r", "").Trim();
        if (IsLikelyUntranslatedEcho(text, clean, targetLang) && HasMultiWordOcrCandidate(text))
        {
            string retryPrompt =
                $"以下文本来自图片OCR识别（可能存在少量拼写残缺或漏字），请根据上下文推断语义并准确翻译为{tgtName}，只输出译文，不要解释：\n\n{text}";
            var (rOk, rContent, _) = await SendChatAsync(port, retryPrompt, maxTok, stop: null, ct).ConfigureAwait(false);
            if (rOk)
            {
                string retryClean = rContent.Replace("\r", "").Trim();
                if (!string.IsNullOrWhiteSpace(retryClean) && !IsLikelyUntranslatedEcho(text, retryClean, targetLang))
                    clean = retryClean;
                else if (string.IsNullOrWhiteSpace(clean) && !string.IsNullOrWhiteSpace(retryClean))
                    clean = retryClean;
            }
        }

        return (true, string.IsNullOrEmpty(clean) ? text : clean, null);
    }

    private async Task<TextSegmentsTranslationResult> TranslateChunkWithFallbackAsync(
        int port, IReadOnlyList<string> chunk, string tgtName, string targetLang, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (chunk.Count == 0)
            return new() { Success = true, Translations = Array.Empty<string>() };

        if (chunk.Count == 1)
        {
            var (ok, clean, err) = await TranslateSingleLineAsync(port, chunk[0], tgtName, targetLang, ct).ConfigureAwait(false);
            if (!ok) return TextSegmentsTranslationResult.Fail("LOCAL_MT_ERROR", err ?? "本地推理失败");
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

            var lp = await TranslateChunkWithFallbackAsync(port, leftPart, tgtName, targetLang, ct).ConfigureAwait(false);
            if (!lp.Success) return lp;
            var rp = await TranslateChunkWithFallbackAsync(port, rightPart, tgtName, targetLang, ct).ConfigureAwait(false);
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
        {
            List<int>? echoIndices = null;
            for (int i = 0; i < chunk.Count; i++)
            {
                if (IsLikelyUntranslatedEcho(chunk[i], lines[i], targetLang))
                    (echoIndices ??= new List<int>()).Add(i);
            }

            if (echoIndices is { Count: > 0 })
            {
                AppLogger.Info($"[本地翻译·混元] 批量输出检出 {echoIndices.Count}/{chunk.Count} 条未译回显，改用单句模式重试");
                var retryTasks = echoIndices.Select(async idx =>
                {
                    var r = await TranslateSingleLineAsync(port, chunk[idx], tgtName, targetLang, ct).ConfigureAwait(false);
                    return (Index: idx, r.Ok, r.Content);
                }).ToArray();
                var retryResults = await Task.WhenAll(retryTasks).ConfigureAwait(false);
                foreach (var item in retryResults)
                {
                    if (item.Ok && !string.IsNullOrWhiteSpace(item.Content))
                        lines[item.Index] = item.Content;
                }
            }

            return new() { Success = true, Translations = lines };
        }

        // 行数不齐时二分拆分递归兜底（不走逐条串行）
        int mid = chunk.Count / 2;
        var left = new List<string>(mid);
        var right = new List<string>(chunk.Count - mid);
        for (int i = 0; i < mid; i++) left.Add(chunk[i]);
        for (int i = mid; i < chunk.Count; i++) right.Add(chunk[i]);

        var lr = await TranslateChunkWithFallbackAsync(port, left, tgtName, targetLang, ct).ConfigureAwait(false);
        if (!lr.Success) return lr;
        var rr = await TranslateChunkWithFallbackAsync(port, right, tgtName, targetLang, ct).ConfigureAwait(false);
        if (!rr.Success) return rr;

        var merged = new List<string>(chunk.Count);
        merged.AddRange(lr.Translations);
        merged.AddRange(rr.Translations);
        return new() { Success = true, Translations = merged };
    }

    private static bool IsLikelyUntranslatedEcho(string source, string target, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (string.IsNullOrWhiteSpace(target)) return true;

        string trimmedSrc = source.Trim();
        if (trimmedSrc.StartsWith('@')
            || trimmedSrc.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmedSrc.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmedSrc.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return false;

        // 忽略无空格的短全大写缩写（如 FPS、C4D、PNG、HTML），保留真实短词（如 CAMP、SALE、FREE、MENU）
        if (trimmedSrc.Length <= 5 && !trimmedSrc.Contains(' '))
        {
            bool allUpperOrDigit = true;
            bool hasDigit = false;
            bool hasVowel = false;
            for (int i = 0; i < trimmedSrc.Length; i++)
            {
                char c = trimmedSrc[i];
                if (c >= '0' && c <= '9') { hasDigit = true; continue; }
                if (c >= 'A' && c <= 'Z')
                {
                    if (c is 'A' or 'E' or 'I' or 'O' or 'U' or 'Y') hasVowel = true;
                    continue;
                }
                allUpperOrDigit = false;
                break;
            }
            if (allUpperOrDigit && (trimmedSrc.Length <= 3 || hasDigit || !hasVowel))
                return false;
        }

        CountScripts(trimmedSrc, out int srcCjk, out int srcKana, out int srcHangul,
            out int srcCyrillic, out int srcArabic, out int srcThai, out int srcLatin, out int srcWords);
        int srcTotalLetters = srcCjk + srcKana + srcHangul + srcCyrillic + srcArabic + srcThai + srcLatin;
        if (srcTotalLetters < 3) return false;

        string tgt = (targetLang ?? "zh").Trim().ToLowerInvariant();
        if (tgt is "zh" or "zh-cn" or "zh-chs" or "cht" or "zh-tw" or "zh-hant")
        {
            int srcOther = srcTotalLetters - srcCjk;
            if (srcCjk >= 2 && srcCjk >= srcOther) return false;
        }
        else if (tgt is "ja" or "jp")
        {
            if (srcKana >= 1) return false;
        }
        else if (tgt is "ko" or "kor")
        {
            if (srcHangul >= 1) return false;
        }
        else if (tgt is "ru")
        {
            if (srcCyrillic >= 2 && srcCyrillic >= srcLatin) return false;
        }
        else if (tgt is "ar" or "ara")
        {
            if (srcArabic >= 2) return false;
        }
        else if (tgt is "th")
        {
            if (srcThai >= 2) return false;
        }

        string normSrc = NormalizeForEchoCheck(trimmedSrc);
        string normTgt = NormalizeForEchoCheck(target);
        if (normSrc.Length == 0) return false;

        if (tgt is "zh" or "zh-cn" or "zh-chs" or "cht" or "zh-tw" or "zh-hant")
        {
            CountScripts(target, out int tgtCjk, out _, out _, out _, out _, out _, out _, out _);
            if (tgtCjk == 0)
            {
                if (string.Equals(normSrc, normTgt, StringComparison.Ordinal)
                    || ComputeCharOverlapRatio(normSrc, normTgt) >= 0.72)
                    return true;
            }
            return false;
        }

        if (string.Equals(normSrc, normTgt, StringComparison.Ordinal))
        {
            bool targetIsNonLatin = tgt is "ja" or "jp" or "ko" or "kor" or "ru" or "ar" or "ara" or "th";
            int srcNonLatin = srcCjk + srcKana + srcHangul + srcCyrillic + srcArabic + srcThai;
            if (targetIsNonLatin || srcNonLatin >= 2 || srcWords >= 2)
                return true;
        }

        return false;
    }

    private static bool HasMultiWordOcrCandidate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        CountScripts(text, out int cjk, out int kana, out int hangul,
            out int cyrillic, out int arabic, out int thai, out int latin, out int words);
        int totalLetters = cjk + kana + hangul + cyrillic + arabic + thai + latin;
        return words >= 3 && totalLetters >= 14;
    }

    private static void CountScripts(
        string text,
        out int cjk, out int kana, out int hangul,
        out int cyrillic, out int arabic, out int thai,
        out int latin, out int letterWords)
    {
        cjk = kana = hangul = cyrillic = arabic = thai = latin = letterWords = 0;
        int curWordLen = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int cp = c;
            if (char.IsLetter(c))
            {
                curWordLen++;
            }
            else
            {
                if (curWordLen >= 2) letterWords++;
                curWordLen = 0;
            }

            if ((cp >= 0x4E00 && cp <= 0x9FFF) || (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0xF900 && cp <= 0xFAFF))
                cjk++;
            else if ((cp >= 0x3040 && cp <= 0x309F) || (cp >= 0x30A0 && cp <= 0x30FF) || (cp >= 0x31F0 && cp <= 0x31FF))
                kana++;
            else if ((cp >= 0xAC00 && cp <= 0xD7AF) || (cp >= 0x1100 && cp <= 0x11FF) || (cp >= 0x3130 && cp <= 0x318F))
                hangul++;
            else if (cp >= 0x0400 && cp <= 0x04FF)
                cyrillic++;
            else if ((cp >= 0x0600 && cp <= 0x06FF) || (cp >= 0x0750 && cp <= 0x077F) || (cp >= 0x08A0 && cp <= 0x08FF))
                arabic++;
            else if (cp >= 0x0E00 && cp <= 0x0E7F)
                thai++;
            else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                     || (cp >= 0x00C0 && cp <= 0x024F)
                     || (cp >= 0x1E00 && cp <= 0x1EFF))
                latin++;
        }
        if (curWordLen >= 2) letterWords++;
    }

    private static string NormalizeForEchoCheck(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static double ComputeCharOverlapRatio(string normSrc, string normTgt)
    {
        if (normSrc.Length == 0 || normTgt.Length == 0) return 0;
        var counts = new Dictionary<char, int>(normSrc.Length);
        for (int i = 0; i < normSrc.Length; i++)
        {
            char c = normSrc[i];
            counts.TryGetValue(c, out int n);
            counts[c] = n + 1;
        }
        int matched = 0;
        for (int i = 0; i < normTgt.Length; i++)
        {
            char c = normTgt[i];
            if (counts.TryGetValue(c, out int n) && n > 0)
            {
                matched++;
                counts[c] = n - 1;
            }
        }
        return matched / (double)Math.Max(normSrc.Length, normTgt.Length);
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
            _lastIdleMinutes = idleMinutes < 0 ? -1 : Math.Clamp(idleMinutes, 0, 60);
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
                if (_lastIdleMinutes == 0)
                    stopNow = true;
                else if (_lastIdleMinutes > 0)
                    ArmIdleTimerLocked(_lastIdleMinutes);
            }
        }
        if (stopNow) Stop();
    }

    private void ScheduleIdleStopIfIdle()
    {
        lock (_stateLock)
        {
            if (_lastIdleMinutes < 0) return;
            if (_activeRequests == 0 && _process != null && !_process.HasExited)
            {
                int mins = Math.Max(1, _lastIdleMinutes); // 预拉起后至少保活 1 分钟等 OCR 完毕
                ArmIdleTimerLocked(mins);
            }
        }
    }

    /// <summary>更新空闲释放策略；若当前空闲立即生效（0 在后台退出子进程，&gt;0 重置计时器，&lt;0 保持常驻）。</summary>
    public void ApplyIdlePolicyIfIdle(int idleMinutes)
    {
        bool stopNow = false;
        lock (_stateLock)
        {
            _lastIdleMinutes = idleMinutes < 0 ? -1 : Math.Clamp(idleMinutes, 0, 60);
            if (_activeRequests > 0) return;
            if (_lastIdleMinutes < 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
            }
            else if (_lastIdleMinutes == 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                stopNow = _process != null && !_process.HasExited;
            }
            else if (_process != null && !_process.HasExited)
            {
                ArmIdleTimerLocked(_lastIdleMinutes);
            }
        }
        if (stopNow)
        {
            _ = Task.Run(() =>
            {
                bool shouldStop;
                lock (_stateLock) shouldStop = _activeRequests == 0 && _lastIdleMinutes == 0 && _process != null && !_process.HasExited;
                if (shouldStop) Stop();
            });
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
