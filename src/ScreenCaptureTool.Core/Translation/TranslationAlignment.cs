using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>相对于完整原文／译文的 UTF-16 范围；只由同次翻译响应中的可靠对应信息建立。</summary>
public sealed record TranslationTextPair(int SourceStart, int SourceLength, int TargetStart, int TargetLength);
public readonly record struct TranslationSourceSpan(int Start, int Length);

public sealed class TextSegmentsTranslationResult
{
    public bool Success { get; init; }
    public IReadOnlyList<string> Translations { get; init; } = Array.Empty<string>();
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public static TextSegmentsTranslationResult Fail(string? code, string? message) => new() { ErrorCode = code, ErrorMessage = message };
}

public sealed partial class TranslationService
{
    /// <summary>按句末标点及原始换行切分；保留偏移，不把小数、常用缩写或 UTF-16 代理对拆开。</summary>
    public static IReadOnlyList<TranslationSourceSpan> SplitSentences(string text)
    {
        var result = new List<TranslationSourceSpan>();
        int start = 0;
        void Add(int end)
        {
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (end > start) result.Add(new(start, end - start));
        }
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n') { Add(i); start = i + 1; continue; }
            if ("。！？!?；;.".IndexOf(c) < 0) continue;
            if (c == '.')
            {
                if (i > 0 && i + 1 < text.Length && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1])) continue;
                int word = i - 1;
                while (word >= start && char.IsLetter(text[word])) word--;
                string token = text.Substring(word + 1, i - word - 1);
                if (new[] { "Mr", "Mrs", "Ms", "Dr", "Prof", "vs", "etc" }.Contains(token, StringComparer.OrdinalIgnoreCase)) continue;
                if (i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1])) continue;
                if (token.Length == 1 && char.IsUpper(token[0])) continue;
            }
            int end = i + 1;
            while (end < text.Length && "。！？!?\"'”’」』)）]】".IndexOf(text[end]) >= 0) end++;
            Add(end); start = end; i = end - 1;
        }
        Add(text.Length);
        return result;
    }

    /// <summary>图片区域按 ID 合批，Index 每批最多 64 项／4000 字符；支持可选逐条完成回调实现渐进式上屏。
    /// 非翻译符号/数字/账号（如 ×5、1/13、7.07-7.10、@账号）统一 0ms 原样透传，不耗费引擎请求。</summary>
    public async Task<TextSegmentsTranslationResult> TranslateSegmentsAsync(IReadOnlyList<string> segments,
        string sourceLang, string targetLang, CancellationToken ct = default,
        Action<int, string>? onUnitCompleted = null)
    {
        if (_provider == null) return TextSegmentsTranslationResult.Fail("NOT_CONFIGURED", "未启用翻译服务");
        if (segments.Count == 0)
            return new() { Success = true, Translations = Array.Empty<string>() };

        var finalResults = new string[segments.Count];
        var activeIndices = new List<int>(segments.Count);
        var activeSegments = new List<string>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
        {
            string seg = segments[i] ?? string.Empty;
            if (TranslationTextFilter.IsNonTranslatablePassthrough(seg))
            {
                finalResults[i] = seg;
                onUnitCompleted?.Invoke(i, seg);
            }
            else
            {
                activeIndices.Add(i);
                activeSegments.Add(seg);
            }
        }

        if (activeIndices.Count == 0)
            return new() { Success = true, Translations = finalResults };

        Action<int, string>? wrappedCallback = onUnitCompleted == null
            ? null
            : (subIdx, val) =>
            {
                if (subIdx >= 0 && subIdx < activeIndices.Count)
                {
                    int origIdx = activeIndices[subIdx];
                    finalResults[origIdx] = val;
                    onUnitCompleted(origIdx, val);
                }
            };

        TextSegmentsTranslationResult subResult;
        if (_provider is LocalMtTranslationProvider localMt)
        {
            subResult = await localMt.TranslateSegmentsAsync(activeSegments, sourceLang, targetLang, ct, wrappedCallback).ConfigureAwait(false);
        }
        else if (_provider is BingTranslationProvider bing)
        {
            subResult = await bing.TranslateSegmentsAsync(activeSegments, sourceLang, targetLang, ct, wrappedCallback).ConfigureAwait(false);
        }
        else if (_provider is AiTranslationProvider ai)
        {
            subResult = await ai.TranslateSegmentsAsync(activeSegments, sourceLang, targetLang, ct, wrappedCallback).ConfigureAwait(false);
        }
        else if (_provider is BaiduTranslationProvider baidu)
        {
            subResult = await TranslateChunkedWithCallbackAsync(
                (batch, s, t, token) => baidu.TranslateSegmentsBatchAsync(batch, s, t, token),
                activeSegments, sourceLang, targetLang, ct, wrappedCallback).ConfigureAwait(false);
        }
        else if (_provider is YoudaoTranslationProvider youdao)
        {
            subResult = await TranslateChunkedWithCallbackAsync(
                (batch, s, t, token) => youdao.TranslateSegmentsBatchAsync(batch, s, t, token),
                activeSegments, sourceLang, targetLang, ct, wrappedCallback).ConfigureAwait(false);
        }
        else
        {
            var results = new List<string>(activeSegments.Count);
            for (int i = 0; i < activeSegments.Count; i++)
            {
                if (i > 0) await Task.Delay(1100, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var translated = await TranslateTextAsync(activeSegments[i], sourceLang, targetLang, ct).ConfigureAwait(false);
                if (!translated.Success && translated.ErrorCode is "411" or "54003" or "59004" or "RATE_LIMITED")
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    translated = await TranslateTextAsync(activeSegments[i], sourceLang, targetLang, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                if (!translated.Success || string.IsNullOrWhiteSpace(translated.TranslatedText))
                    return TextSegmentsTranslationResult.Fail(translated.ErrorCode ?? "EMPTY_RESULT", translated.ErrorMessage ?? "翻译服务未返回对应译文");
                results.Add(translated.TranslatedText);
                wrappedCallback?.Invoke(i, translated.TranslatedText);
            }
            subResult = new() { Success = true, Translations = results };
        }

        if (!subResult.Success)
            return subResult;
        if (subResult.Translations.Count != activeIndices.Count)
            return TextSegmentsTranslationResult.Fail("BATCH_MISMATCH", "分段翻译条数不匹配");

        for (int k = 0; k < activeIndices.Count; k++)
            finalResults[activeIndices[k]] = subResult.Translations[k];

        return new() { Success = true, Translations = finalResults };
    }

    /// <summary>百度/有道超长文本按 ≤1500 字切批顺序调用，每完成一批立即回调上屏，同时严控 QPS。</summary>
    private async Task<TextSegmentsTranslationResult> TranslateChunkedWithCallbackAsync(
        Func<IReadOnlyList<string>, string, string, CancellationToken, Task<TextSegmentsTranslationResult>> batchCall,
        IReadOnlyList<string> segments, string sourceLang, string targetLang, CancellationToken ct,
        Action<int, string>? onUnitCompleted)
    {
        if (segments.Count == 0)
            return new() { Success = true, Translations = Array.Empty<string>() };

        int totalChars = segments.Sum(s => (s?.Length ?? 0) + 1);
        if (totalChars <= 1500 || segments.Count == 1)
        {
            var singleBatch = await TranslateBatchDivideAndConquerAsync(batchCall, segments, sourceLang, targetLang, ct).ConfigureAwait(false);
            if (singleBatch.Success && onUnitCompleted != null)
            {
                for (int k = 0; k < singleBatch.Translations.Count; k++)
                    onUnitCompleted(k, singleBatch.Translations[k]);
            }
            return singleBatch;
        }

        var merged = new List<string>(segments.Count);
        int i = 0;
        bool firstChunk = true;
        while (i < segments.Count)
        {
            if (!firstChunk) await Task.Delay(1100, ct).ConfigureAwait(false);
            firstChunk = false;

            int start = i;
            int chars = 0;
            var chunk = new List<string>();
            while (i < segments.Count)
            {
                int len = (segments[i]?.Length ?? 0) + 1;
                if (chunk.Count > 0 && chars + len > 1500) break;
                chunk.Add(segments[i]);
                chars += len;
                i++;
            }

            var chunkRes = await TranslateBatchDivideAndConquerAsync(batchCall, chunk, sourceLang, targetLang, ct).ConfigureAwait(false);
            if (!chunkRes.Success) return chunkRes;

            for (int k = 0; k < chunkRes.Translations.Count; k++)
            {
                merged.Add(chunkRes.Translations[k]);
                onUnitCompleted?.Invoke(start + k, chunkRes.Translations[k]);
            }
        }
        return new() { Success = true, Translations = merged };
    }

    public Task<TextTranslationResult> TranslateTextAlignedAsync(string source, string sourceLang,
        string targetLang, CancellationToken ct = default) => TranslateDocumentAsync(source, sourceLang, targetLang, null, ct);

    /// <summary>通用分治批量重试（百度/有道共用）：若某批出现条数不一致，则对半拆分重试而非逐条退回串行。</summary>
    private async Task<TextSegmentsTranslationResult> TranslateBatchDivideAndConquerAsync(
        Func<IReadOnlyList<string>, string, string, CancellationToken, Task<TextSegmentsTranslationResult>> batchCall,
        IReadOnlyList<string> segments, string sourceLang, string targetLang, CancellationToken ct)
    {
        if (segments.Count == 0)
            return new() { Success = true, Translations = new List<string>() };

        if (segments.Count == 1)
        {
            ct.ThrowIfCancellationRequested();
            var single = await TranslateTextAsync(segments[0], sourceLang, targetLang, ct).ConfigureAwait(false);
            if (!single.Success && single.ErrorCode is "411" or "1411" or "5411" or "54003" or "59004" or "RATE_LIMITED")
            {
                await Task.Delay(1200, ct).ConfigureAwait(false);
                single = await TranslateTextAsync(segments[0], sourceLang, targetLang, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!single.Success || string.IsNullOrWhiteSpace(single.TranslatedText))
                return TextSegmentsTranslationResult.Fail(single.ErrorCode ?? "EMPTY_RESULT", single.ErrorMessage ?? "翻译服务未返回对应译文");
            return new() { Success = true, Translations = new List<string> { single.TranslatedText } };
        }

        var batchRes = await batchCall(segments, sourceLang, targetLang, ct).ConfigureAwait(false);
        if (!batchRes.Success && batchRes.ErrorCode is "411" or "1411" or "5411" or "54003" or "59004" or "RATE_LIMITED")
        {
            await Task.Delay(1200, ct).ConfigureAwait(false);
            batchRes = await batchCall(segments, sourceLang, targetLang, ct).ConfigureAwait(false);
        }
        if (batchRes.Success || batchRes.ErrorCode != "BATCH_MISMATCH")
            return batchRes;

        int mid = segments.Count / 2;
        var left = new List<string>(mid);
        for (int i = 0; i < mid; i++) left.Add(segments[i]);
        var right = new List<string>(segments.Count - mid);
        for (int i = mid; i < segments.Count; i++) right.Add(segments[i]);

        var leftRes = await TranslateBatchDivideAndConquerAsync(batchCall, left, sourceLang, targetLang, ct).ConfigureAwait(false);
        if (!leftRes.Success) return leftRes;
        await Task.Delay(1100, ct).ConfigureAwait(false);
        var rightRes = await TranslateBatchDivideAndConquerAsync(batchCall, right, sourceLang, targetLang, ct).ConfigureAwait(false);
        if (!rightRes.Success) return rightRes;

        var merged = new List<string>(segments.Count);
        merged.AddRange(leftRes.Translations);
        merged.AddRange(rightRes.Translations);
        return new() { Success = true, Translations = merged };
    }
}
