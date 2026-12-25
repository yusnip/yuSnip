#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ScreenCaptureTool.Core.Ai;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// AI 大模型翻译提供者（复用「AI 模型」板块已配置的 OpenAI / Anthropic 协议接口与模型）。
/// 默认关闭深度思考以加快响应并节省 Token；批量分段采用编号流式解析 + 缺项自动补译，100% NativeAOT 安全。
/// </summary>
public sealed class AiTranslationProvider : ITranslationProvider
{
    private static readonly Regex NumberedLineRegex = new(
        @"^\s*(?:\[(\d+)\]|【(\d+)】|(\d+)[\.\)）])\s*(.*)$",
        RegexOptions.Compiled);

    private readonly AiProtocolType _protocol;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly bool _disableThinking;
    private readonly int _timeoutSeconds;

    public AiTranslationProvider(TranslationConfig config)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));
        _protocol = config.AiProtocol;
        _baseUrl = (config.AiBaseUrl ?? string.Empty).Trim();
        _apiKey = config.AiApiKey ?? string.Empty;
        _model = (config.AiModel ?? string.Empty).Trim();
        _disableThinking = config.AiDisableThinking;
        _timeoutSeconds = Math.Clamp(config.TimeoutMs > 0 ? config.TimeoutMs / 1000 : 60, 10, 300);
    }

    public TranslationProvider ProviderType => TranslationProvider.Ai;

    public async Task<(bool ok, string? errorMessage)> ValidateAsync(CancellationToken ct = default)
    {
        var r = await TranslateTextAsync("Hello", "en", "zh", ct).ConfigureAwait(false);
        return (r.Success, r.ErrorMessage);
    }

    public async Task<TextTranslationResult> TranslateTextAsync(
        string text, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            return TextTranslationResult.Ok(string.Empty);

        if (string.IsNullOrWhiteSpace(_baseUrl) || string.IsNullOrWhiteSpace(_model))
            return TextTranslationResult.Fail("NOT_CONFIGURED", "请先在「AI 模型」中配置可用的服务商地址与模型");

        string prompt = BuildSinglePrompt(text, sourceLang, targetLang);
        try
        {
            var sb = new StringBuilder();
            var filter = new StreamingThinkingFilter(c => sb.Append(c), _ => { });
            var req = BuildRequest(prompt);
            await AiVisionService.Instance.AnalyzeTextStreamAsync(
                req, chunk => filter.Feed(chunk), null, ct, disableThinking: _disableThinking).ConfigureAwait(false);
            filter.Flush();

            string translated = CleanSingleOutput(sb.ToString());
            if (string.IsNullOrWhiteSpace(translated))
                return TextTranslationResult.Fail("EMPTY_RESULT", "AI 模型未返回译文");

            return TextTranslationResult.Ok(translated);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return TextTranslationResult.Fail("TIMEOUT", "AI 翻译请求超时，请重试或关闭深度思考");
        }
        catch (HttpRequestException ex)
        {
            return TextTranslationResult.Fail("HTTP_ERROR", ex.Message);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[翻译·AI] 调用异常：{ex.GetType().Name} - {ex.Message}");
            return TextTranslationResult.Fail("AI_ERROR", "AI 翻译失败：" + ex.Message);
        }
    }

    public async Task<TextSegmentsTranslationResult> TranslateSegmentsAsync(
        IReadOnlyList<string> segments,
        string sourceLang,
        string targetLang,
        CancellationToken ct = default,
        Action<int, string>? onUnitCompleted = null)
    {
        if (segments.Count == 0)
            return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };

        if (string.IsNullOrWhiteSpace(_baseUrl) || string.IsNullOrWhiteSpace(_model))
            return TextSegmentsTranslationResult.Fail("NOT_CONFIGURED", "请先在「AI 模型」中配置可用的服务商地址与模型");

        const int maxBatchItems = 16;
        const int maxBatchChars = 2400;
        var results = new string[segments.Count];

        int i = 0;
        while (i < segments.Count)
        {
            ct.ThrowIfCancellationRequested();
            int start = i;
            int chars = 0;
            var batch = new List<string>(maxBatchItems);
            while (i < segments.Count && batch.Count < maxBatchItems)
            {
                int len = (segments[i]?.Length ?? 0) + 8;
                if (batch.Count > 0 && chars + len > maxBatchChars) break;
                batch.Add(segments[i] ?? string.Empty);
                chars += len;
                i++;
            }

            if (batch.Count == 1)
            {
                var single = await TranslateTextAsync(batch[0], sourceLang, targetLang, ct).ConfigureAwait(false);
                if (!single.Success)
                    return TextSegmentsTranslationResult.Fail(single.ErrorCode, single.ErrorMessage);
                results[start] = single.TranslatedText ?? string.Empty;
                onUnitCompleted?.Invoke(start, results[start]);
                continue;
            }

            var batchRes = await TranslateBatchStreamingAsync(batch, start, sourceLang, targetLang, ct, results, onUnitCompleted).ConfigureAwait(false);
            if (!batchRes.Success)
                return batchRes;
        }

        return new TextSegmentsTranslationResult { Success = true, Translations = results };
    }

    private async Task<TextSegmentsTranslationResult> TranslateBatchStreamingAsync(
        List<string> batch,
        int batchStart,
        string sourceLang,
        string targetLang,
        CancellationToken ct,
        string[] results,
        Action<int, string>? onUnitCompleted)
    {
        var promptBuilder = new StringBuilder(batch.Count * 64 + 256);
        string targetName = TranslationLanguage.GetDisplayName(targetLang);
        string sourceClause = string.IsNullOrWhiteSpace(sourceLang) || string.Equals(sourceLang, TranslationLanguage.Auto, StringComparison.OrdinalIgnoreCase)
            ? "自动识别源语言"
            : $"从{TranslationLanguage.GetDisplayName(sourceLang)}";

        promptBuilder.Append("你是专业翻译引擎。请")
            .Append(sourceClause)
            .Append("将以下每一条文本准确、自然地翻译为")
            .Append(targetName)
            .Append("。\n严格要求：\n")
            .Append("1. 必须逐条输出，每条占一行，格式严格保持为 [编号] 译文（例如 [1] 译文）。\n")
            .Append("2. 保留原有编号、专有名词、网址、邮箱、数字和符号，不要合并或拆行。\n")
            .Append("3. 只输出翻译结果本身，不要添加任何解释、引号、前言或 Markdown 代码块。\n\n");

        for (int k = 0; k < batch.Count; k++)
        {
            string normalized = FlattenLineBreaks(batch[k]);
            promptBuilder.Append('[').Append(k + 1).Append("] ").AppendLine(normalized);
        }

        var delivered = new bool[batch.Count];
        var rawOut = new StringBuilder();
        var lineBuf = new StringBuilder();
        object stateLock = new();

        void TryDeliverLine(string line)
        {
            if (!TryParseNumberedLine(line, batch.Count, out int zeroIdx, out string value))
                return;
            if (string.IsNullOrWhiteSpace(value))
                return;

            bool shouldNotify = false;
            lock (stateLock)
            {
                if (!delivered[zeroIdx])
                {
                    delivered[zeroIdx] = true;
                    results[batchStart + zeroIdx] = value;
                    shouldNotify = true;
                }
            }
            if (shouldNotify)
                onUnitCompleted?.Invoke(batchStart + zeroIdx, value);
        }

        void OnContentChunk(string chunk)
        {
            rawOut.Append(chunk);
            for (int c = 0; c < chunk.Length; c++)
            {
                char ch = chunk[c];
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    if (lineBuf.Length > 0)
                    {
                        TryDeliverLine(lineBuf.ToString());
                        lineBuf.Clear();
                    }
                }
                else
                {
                    lineBuf.Append(ch);
                }
            }
        }

        try
        {
            var filter = new StreamingThinkingFilter(OnContentChunk, _ => { });
            var req = BuildRequest(promptBuilder.ToString());
            await AiVisionService.Instance.AnalyzeTextStreamAsync(
                req, chunk => filter.Feed(chunk), null, ct, disableThinking: _disableThinking).ConfigureAwait(false);
            filter.Flush();
            if (lineBuf.Length > 0)
            {
                TryDeliverLine(lineBuf.ToString());
                lineBuf.Clear();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return TextSegmentsTranslationResult.Fail("TIMEOUT", "AI 翻译请求超时，请重试或关闭深度思考");
        }
        catch (HttpRequestException ex)
        {
            return TextSegmentsTranslationResult.Fail("HTTP_ERROR", ex.Message);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[翻译·AI] 批量调用异常：{ex.GetType().Name} - {ex.Message}");
            return TextSegmentsTranslationResult.Fail("AI_ERROR", "AI 翻译失败：" + ex.Message);
        }

        // 若模型遗漏了个别编号，按缺失项数量做二分重译或限量并发单条补译
        var missing = new List<int>();
        for (int k = 0; k < batch.Count; k++)
        {
            if (!delivered[k]) missing.Add(k);
        }

        if (missing.Count == 0)
            return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };

        // 兜底一次全量正则再解析（防极端换行/代码块包裹）
        var parsedFallback = ParseNumberedLines(rawOut.ToString(), batch.Count);
        for (int m = missing.Count - 1; m >= 0; m--)
        {
            int idx = missing[m];
            if (parsedFallback.TryGetValue(idx, out string? val) && !string.IsNullOrWhiteSpace(val))
            {
                delivered[idx] = true;
                results[batchStart + idx] = val;
                onUnitCompleted?.Invoke(batchStart + idx, val);
                missing.RemoveAt(m);
            }
        }

        if (missing.Count == 0)
            return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };

        if (missing.Count >= 4 && missing.Count < batch.Count)
        {
            int mid = missing.Count / 2;
            var leftBatch = missing.Take(mid).Select(idx => batch[idx]).ToList();
            var rightBatch = missing.Skip(mid).Select(idx => batch[idx]).ToList();
            var leftRes = new string[leftBatch.Count];
            var rightRes = new string[rightBatch.Count];

            var lr = await TranslateBatchStreamingAsync(leftBatch, 0, sourceLang, targetLang, ct, leftRes, null).ConfigureAwait(false);
            if (!lr.Success) return lr;
            var rr = await TranslateBatchStreamingAsync(rightBatch, 0, sourceLang, targetLang, ct, rightRes, null).ConfigureAwait(false);
            if (!rr.Success) return rr;

            for (int k = 0; k < leftBatch.Count; k++)
            {
                int orig = missing[k];
                results[batchStart + orig] = leftRes[k];
                onUnitCompleted?.Invoke(batchStart + orig, leftRes[k]);
            }
            for (int k = 0; k < rightBatch.Count; k++)
            {
                int orig = missing[mid + k];
                results[batchStart + orig] = rightRes[k];
                onUnitCompleted?.Invoke(batchStart + orig, rightRes[k]);
            }
            return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };
        }

        // 1–3 条缺失或整批未按编号返回：限量并发（<=3）逐条补译
        using var gate = new SemaphoreSlim(3, 3);
        string? firstErrCode = null;
        string? firstErrMsg = null;

        var tasks = missing.Select(async idx =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var r = await TranslateTextAsync(batch[idx], sourceLang, targetLang, ct).ConfigureAwait(false);
                if (!r.Success)
                {
                    lock (stateLock)
                    {
                        firstErrCode ??= r.ErrorCode;
                        firstErrMsg ??= r.ErrorMessage;
                    }
                    return;
                }
                string val = r.TranslatedText ?? string.Empty;
                results[batchStart + idx] = val;
                onUnitCompleted?.Invoke(batchStart + idx, val);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (firstErrMsg != null)
            return TextSegmentsTranslationResult.Fail(firstErrCode ?? "AI_ERROR", firstErrMsg);

        return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };
    }

    public Task<ImageTranslationResult> TranslateImageAsync(
        byte[] imageBytes, string sourceLang, string targetLang, CancellationToken ct = default)
        => Task.FromResult(ImageTranslationResult.Fail(
            ImageTranslationFailure.Unknown,
            "AI 模型图片翻译走本机合成管线"));

    private AiVisionRequest BuildRequest(string prompt) => new()
    {
        Protocol = _protocol,
        BaseUrl = _baseUrl,
        ApiKey = _apiKey,
        Model = _model,
        Prompt = prompt,
        TimeoutSeconds = _timeoutSeconds,
    };

    private static string BuildSinglePrompt(string text, string sourceLang, string targetLang)
    {
        string targetName = TranslationLanguage.GetDisplayName(targetLang);
        string sourceClause = string.IsNullOrWhiteSpace(sourceLang) || string.Equals(sourceLang, TranslationLanguage.Auto, StringComparison.OrdinalIgnoreCase)
            ? "自动识别源语言"
            : $"从{TranslationLanguage.GetDisplayName(sourceLang)}";

        return $"你是专业翻译引擎。请{sourceClause}将下面文本准确、自然地翻译为{targetName}。只输出译文结果本身，保留专有名词、网址、邮箱、数字与原有换行，不要添加任何解释、引号、前言或 Markdown 代码块。\n\n{text}";
    }

    private static string FlattenLineBreaks(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string CleanSingleOutput(string raw)
    {
        string s = (raw ?? string.Empty).Trim();
        if (s.StartsWith("```", StringComparison.Ordinal) && s.EndsWith("```", StringComparison.Ordinal) && s.Length >= 6)
        {
            int firstNewline = s.IndexOf('\n');
            if (firstNewline >= 0 && firstNewline < s.Length - 3)
                s = s.Substring(firstNewline + 1, s.Length - firstNewline - 4).Trim();
        }
        return s;
    }

    private static bool TryParseNumberedLine(string rawLine, int expectedCount, out int zeroBasedIndex, out string text)
    {
        zeroBasedIndex = -1;
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(rawLine)) return false;

        string line = rawLine.Trim();
        var m = NumberedLineRegex.Match(line);
        if (!m.Success) return false;

        string numStr = m.Groups[1].Success ? m.Groups[1].Value
            : m.Groups[2].Success ? m.Groups[2].Value
            : m.Groups[3].Value;
        if (!int.TryParse(numStr, out int oneBased)) return false;
        if (oneBased < 1 || oneBased > expectedCount) return false;

        zeroBasedIndex = oneBased - 1;
        text = m.Groups[4].Value.Trim();
        return true;
    }

    /// <summary>从模型完整输出中提取编号译文映射（0-based 索引 → 译文）。</summary>
    public static Dictionary<int, string> ParseNumberedLines(string raw, int expectedCount)
    {
        var map = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(raw) || expectedCount <= 0) return map;

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        foreach (var line in lines)
        {
            if (TryParseNumberedLine(line, expectedCount, out int idx, out string val) &&
                !string.IsNullOrWhiteSpace(val) &&
                !map.ContainsKey(idx))
            {
                map[idx] = val;
            }
        }
        return map;
    }
}
