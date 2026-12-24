#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 微软翻译（国内直连 <c>cn.bing.com/ttranslatev3</c>，免密钥、免下载，支持百余语种）。
/// 会话凭据（Cookie / IG / IID / key / token）缓存 20 分钟并支持失效自动刷新一次。
/// 全程使用 <see cref="JsonDocument"/>，100% NativeAOT 安全。
/// </summary>
public sealed class BingTranslationProvider : ITranslationProvider
{
    private const string HomeUrl = "https://cn.bing.com/translator";
    private const string TranslateUrl = "https://cn.bing.com/ttranslatev3?isVertical=1";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private sealed record SessionInfo(string Ig, string Iid, string Key, string Token, DateTime ExpiresUtc);

    private static readonly SemaphoreSlim SessionGate = new(1, 1);
    private static readonly CookieContainer SharedCookies = new();
    private static readonly HttpClient SharedBingClient = new(new HttpClientHandler
    {
        CookieContainer = SharedCookies,
        UseCookies = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    });
    private static SessionInfo? _cachedSession;
    private static int _seq = 1;

    private static readonly Regex IgRegex = new(@"IG:""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex IidRegex = new(@"data-iid=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex AbuseRegex = new(@"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)"",(\d+)\]", RegexOptions.Compiled);

    private readonly int _timeoutMs;

    public BingTranslationProvider(int timeoutMs = 15_000)
    {
        _timeoutMs = timeoutMs > 0 ? timeoutMs : 15_000;
    }

    public TranslationProvider ProviderType => TranslationProvider.Bing;

    public async Task<(bool ok, string? errorMessage)> ValidateAsync(CancellationToken ct = default)
    {
        var r = await TranslateTextAsync("Hello", "en", "zh", ct).ConfigureAwait(false);
        return (r.Success, r.ErrorMessage);
    }

    public async Task<TextTranslationResult> TranslateTextAsync(
        string text, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) return TextTranslationResult.Ok(string.Empty);

        string from = MapBingLang(sourceLang, isSource: true);
        string to = MapBingLang(targetLang, isSource: false);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeoutMs);
            try
            {
                var session = await EnsureSessionAsync(forceRefresh: attempt > 0, timeout.Token).ConfigureAwait(false);
                int seq = Interlocked.Increment(ref _seq);
                string url = $"{TranslateUrl}&&IG={Uri.EscapeDataString(session.Ig)}&IID={Uri.EscapeDataString(session.Iid)}.{seq}";

                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                req.Headers.TryAddWithoutValidation("Referer", HomeUrl);
                req.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("fromLang", from),
                    new KeyValuePair<string, string>("text", text),
                    new KeyValuePair<string, string>("to", to),
                    new KeyValuePair<string, string>("token", session.Token),
                    new KeyValuePair<string, string>("key", session.Key),
                    new KeyValuePair<string, string>("tryFetchingGenderDebiasedTranslations", "true"),
                });

                using var resp = await SharedBingClient.SendAsync(req, timeout.Token).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                    return TextTranslationResult.Fail("RATE_LIMITED", "微软翻译 请求过于频繁，请稍后重试");

                if (!resp.IsSuccessStatusCode)
                {
                    if (attempt == 0 && resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        continue;
                    return TextTranslationResult.Fail("HTTP_" + (int)resp.StatusCode, "微软翻译 暂时不可用，请稍后重试或切换其他引擎");
                }

                if (TryParseTranslation(body, out string translated, out string? detected))
                    return TextTranslationResult.Ok(translated, detected);

                // 会话过期或返回状态异常对象（如 statusCode 205）→ 刷新一次会话重试
                if (attempt == 0) continue;
                return TextTranslationResult.Fail("BAD_RESPONSE", "微软翻译 未返回有效译文，请稍后重试或切换其他引擎");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt == 0) continue;
                return TextTranslationResult.Fail("TIMEOUT", "微软翻译 请求超时，请稍后重试");
            }
            catch (HttpRequestException)
            {
                if (attempt == 0) continue;
                return TextTranslationResult.Fail("NETWORK", "无法连接 微软翻译，请检查网络或切换其他引擎");
            }
            catch (Exception ex) when (attempt == 0)
            {
                AppLogger.Warn($"[翻译·Bing] 会话或解析重试：{ex.Message}");
            }
            catch (Exception ex)
            {
                return TextTranslationResult.Fail("BING_ERROR", "微软翻译 调用失败：" + ex.Message);
            }
        }

        return TextTranslationResult.Fail("BAD_RESPONSE", "微软翻译 暂时不可用");
    }

    /// <summary>
    /// 批量翻译：按换行合批并严格校验行数；若行数不匹配则自动二分拆分重试，
    /// 保证 40+ 个界面文字块通常 1–2 次请求即可完成。
    /// </summary>
    public async Task<TextSegmentsTranslationResult> TranslateSegmentsAsync(
        IReadOnlyList<string> segments, string sourceLang, string targetLang, CancellationToken ct = default,
        Action<int, string>? onUnitCompleted = null)
    {
        if (segments.Count == 0)
            return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };

        // 预热会话一次，避免后续分批各自抢刷
        try { await EnsureSessionAsync(forceRefresh: false, ct).ConfigureAwait(false); } catch { }

        const int maxBatchItems = 12;
        const int maxBatchChars = 1000;
        var slices = new List<(int Start, string[] Items)>();

        int i = 0;
        while (i < segments.Count)
        {
            int start = i;
            int chars = 0;
            while (i < segments.Count && (i - start) < maxBatchItems)
            {
                int len = segments[i].Length + 1;
                if (i > start && chars + len > maxBatchChars) break;
                chars += len;
                i++;
            }

            var slice = new string[i - start];
            for (int k = 0; k < slice.Length; k++) slice[k] = segments[start + k];
            slices.Add((start, slice));
        }

        var results = new string[segments.Count];
        TextSegmentsTranslationResult? firstFailure = null;
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = new Task[slices.Count];
        for (int idx = 0; idx < slices.Count; idx++)
        {
            var (start, slice) = slices[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref firstFailure) != null) return;
                    var batchRes = await TranslateSliceDivideAndConquerAsync(slice, sourceLang, targetLang, ct).ConfigureAwait(false);
                    if (!batchRes.Success)
                    {
                        Interlocked.CompareExchange(ref firstFailure, batchRes, null);
                        return;
                    }
                    for (int k = 0; k < slice.Length; k++)
                    {
                        string val = batchRes.Translations[k];
                        results[start + k] = val;
                        onUnitCompleted?.Invoke(start + k, val);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (firstFailure != null) return firstFailure;

        return new TextSegmentsTranslationResult { Success = true, Translations = results };
    }

    private async Task<TextSegmentsTranslationResult> TranslateSliceDivideAndConquerAsync(
        string[] slice, string sourceLang, string targetLang, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (slice.Length == 1)
        {
            if (string.IsNullOrWhiteSpace(slice[0]))
                return new TextSegmentsTranslationResult { Success = true, Translations = new[] { "" } };
            var single = await TranslateTextAsync(slice[0], sourceLang, targetLang, ct).ConfigureAwait(false);
            if (!single.Success)
                return TextSegmentsTranslationResult.Fail(single.ErrorCode, single.ErrorMessage);
            return new TextSegmentsTranslationResult { Success = true, Translations = new[] { single.TranslatedText ?? "" } };
        }

        // 将单块内部换行临时替换为空格，确保与合并行一一对应
        bool hasNewline = slice.Any(s => s.Contains('\n') || s.Contains('\r'));
        if (!hasNewline)
        {
            string joined = string.Join('\n', slice);
            var joinedRes = await TranslateTextAsync(joined, sourceLang, targetLang, ct).ConfigureAwait(false);
            if (!joinedRes.Success)
                return TextSegmentsTranslationResult.Fail(joinedRes.ErrorCode, joinedRes.ErrorMessage);

            var lines = (joinedRes.TranslatedText ?? "").Replace("\r", "").Split('\n');
            if (lines.Length == slice.Length && lines.All(l => !string.IsNullOrWhiteSpace(l)))
            {
                return new TextSegmentsTranslationResult
                {
                    Success = true,
                    Translations = lines.Select(l => l.Trim()).ToArray()
                };
            }
        }

        int mid = slice.Length / 2;
        var left = await TranslateSliceDivideAndConquerAsync(slice[..mid], sourceLang, targetLang, ct).ConfigureAwait(false);
        if (!left.Success) return left;
        var right = await TranslateSliceDivideAndConquerAsync(slice[mid..], sourceLang, targetLang, ct).ConfigureAwait(false);
        if (!right.Success) return right;

        var combined = new string[slice.Length];
        for (int k = 0; k < mid; k++) combined[k] = left.Translations[k];
        for (int k = 0; k < slice.Length - mid; k++) combined[mid + k] = right.Translations[k];
        return new TextSegmentsTranslationResult { Success = true, Translations = combined };
    }

    public Task<ImageTranslationResult> TranslateImageAsync(
        byte[] imageBytes, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        return Task.FromResult(ImageTranslationResult.Fail(
            ImageTranslationFailure.Unknown, "微软翻译 图片翻译请通过 LocalImageTranslation 管线调用"));
    }

    private async Task<SessionInfo> EnsureSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        var cur = _cachedSession;
        if (!forceRefresh && cur != null && DateTime.UtcNow < cur.ExpiresUtc)
            return cur;

        await SessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cur = _cachedSession;
            if (!forceRefresh && cur != null && DateTime.UtcNow < cur.ExpiresUtc)
                return cur;

            using var req = new HttpRequestMessage(HttpMethod.Get, HomeUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            using var resp = await SharedBingClient.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var igM = IgRegex.Match(html);
            var iidM = IidRegex.Match(html);
            var abM = AbuseRegex.Match(html);
            if (!igM.Success || !abM.Success)
                throw new InvalidOperationException("无法解析 微软翻译 会话凭据");

            string ig = igM.Groups[1].Value;
            string iid = iidM.Success ? iidM.Groups[1].Value : "translator.5028";
            string key = abM.Groups[1].Value;
            string token = abM.Groups[2].Value;
            var info = new SessionInfo(ig, iid, key, token, DateTime.UtcNow.AddMinutes(20));
            _cachedSession = info;
            return info;
        }
        finally
        {
            SessionGate.Release();
        }
    }

    private static bool TryParseTranslation(string json, out string translated, out string? detected)
    {
        translated = "";
        detected = null;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return false;

            var first = doc.RootElement[0];
            if (first.ValueKind != JsonValueKind.Object) return false;
            if (!first.TryGetProperty("translations", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                return false;

            var t0 = arr[0];
            if (t0.ValueKind != JsonValueKind.Object || !t0.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                return false;

            translated = textEl.GetString() ?? "";
            if (first.TryGetProperty("detectedLanguage", out var detObj)
                && detObj.ValueKind == JsonValueKind.Object
                && detObj.TryGetProperty("language", out var detLang)
                && detLang.ValueKind == JsonValueKind.String)
            {
                detected = MapBackFromBingLang(detLang.GetString());
            }
            return translated.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string MapBingLang(string? code, bool isSource)
    {
        if (string.IsNullOrWhiteSpace(code)) return isSource ? "auto-detect" : "zh-Hans";
        return code.Trim().ToLowerInvariant() switch
        {
            "auto" => isSource ? "auto-detect" : "zh-Hans",
            "zh" or "zh-cn" or "zh-chs" or "zh-hans" => "zh-Hans",
            "zh-cht" or "zh-tw" or "zh-hk" or "cht" or "zh-hant" => "zh-Hant",
            "en" => "en",
            "ja" => "ja",
            "ko" => "ko",
            "fr" => "fr",
            "de" => "de",
            "es" => "es",
            "pt" => "pt",
            "id" => "id",
            "ms" => "ms",
            "it" => "it",
            "ru" => "ru",
            "th" => "th",
            "vi" => "vi",
            "ar" => "ar",
            "tr" => "tr",
            _ => isSource ? "auto-detect" : code.Trim(),
        };
    }

    private static string? MapBackFromBingLang(string? bingCode)
    {
        if (string.IsNullOrWhiteSpace(bingCode)) return null;
        return bingCode.Trim().ToLowerInvariant() switch
        {
            "zh-hans" or "zh-chs" or "zh-cn" => TranslationLanguage.ChineseSimplified,
            "zh-hant" or "zh-cht" or "zh-tw" => TranslationLanguage.ChineseTraditional,
            var s => s,
        };
    }
}
