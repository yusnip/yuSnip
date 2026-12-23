#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 统一本地翻译提供者：根据用户所选档位路由至「高精包（混元 Hy-MT3 578MB · 102 语种）」或「轻量包（Opus-MT 110MB · 仅英→中）」。
/// 若当前档位未安装但另一档已就绪，自动降级使用已装档位。
/// </summary>
public sealed class LocalMtTranslationProvider : ITranslationProvider
{
    private readonly TranslationConfig _config;

    public LocalMtTranslationProvider(TranslationConfig config)
    {
        _config = config;
    }

    public TranslationProvider ProviderType => TranslationProvider.Local;

    public Task<(bool ok, string? errorMessage)> ValidateAsync(CancellationToken ct = default)
    {
        if (LocalMtProWorker.Instance.IsModelAvailable || OpusMtService.Instance.IsModelAvailable)
            return Task.FromResult<(bool, string?)>((true, null));
        return Task.FromResult<(bool, string?)>((false, "尚未下载本地翻译模型，请先下载轻量包或高精包"));
    }

    public LocalMtTier ResolveEffectiveTier()
    {
        bool proReady = LocalMtProWorker.Instance.IsModelAvailable;
        bool liteReady = OpusMtService.Instance.IsModelAvailable;
        if (_config.LocalTier == LocalMtTier.Lite)
            return liteReady ? LocalMtTier.Lite : (proReady ? LocalMtTier.Pro : LocalMtTier.Lite);
        return proReady ? LocalMtTier.Pro : (liteReady ? LocalMtTier.Lite : LocalMtTier.Pro);
    }

    public async Task<TextTranslationResult> TranslateTextAsync(
        string text, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        var tier = ResolveEffectiveTier();
        if (tier == LocalMtTier.Lite)
        {
            if (!OpusMtService.Instance.IsModelAvailable)
                return TextTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地翻译模型，请先下载轻量包或高精包");
            if (!IsLiteSupported(text, sourceLang, targetLang))
                return TextTranslationResult.Fail("UNSUPPORTED_LANGUAGE",
                    "轻量包仅支持英语 → 中文，不支持中译英或其他语言。请在设置中切换「高精包（102 语种）」或改用百度/有道翻译。");
            return await OpusMtService.Instance.TranslateTextAsync(text, _config.LocalIdleUnloadMinutes, ct).ConfigureAwait(false);
        }

        return await LocalMtProWorker.Instance.TranslateTextAsync(
            text, sourceLang, targetLang, _config.LocalIdleUnloadMinutes, ct).ConfigureAwait(false);
    }

    public async Task<TextSegmentsTranslationResult> TranslateSegmentsAsync(
        IReadOnlyList<string> segments, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        var tier = ResolveEffectiveTier();
        if (tier == LocalMtTier.Lite)
        {
            if (!OpusMtService.Instance.IsModelAvailable)
                return TextSegmentsTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地翻译模型，请先下载轻量包或高精包");
            string sample = string.Join(' ', segments);
            if (!IsLiteSupported(sample, sourceLang, targetLang))
                return TextSegmentsTranslationResult.Fail("UNSUPPORTED_LANGUAGE",
                    "轻量包仅支持英语 → 中文，不支持中译英或其他语言。请在设置中切换「高精包（102 语种）」或改用百度/有道翻译。");
            return await OpusMtService.Instance.TranslateBatchAsync(segments, _config.LocalIdleUnloadMinutes, ct).ConfigureAwait(false);
        }

        return await LocalMtProWorker.Instance.TranslateBatchAsync(
            segments, sourceLang, targetLang, _config.LocalIdleUnloadMinutes, ct).ConfigureAwait(false);
    }

    public Task<ImageTranslationResult> TranslateImageAsync(
        byte[] imageBytes, string sourceLang, string targetLang, CancellationToken ct = default)
    {
        return Task.FromResult(ImageTranslationResult.Fail(
            ImageTranslationFailure.Unknown, "本地模型图片翻译请通过 LocalImageTranslation 管线调用"));
    }

    private static bool IsLiteSupported(string sample, string sourceLang, string targetLang)
    {
        string tgt = targetLang.ToLowerInvariant();
        if (tgt is not ("zh" or "zh-cn" or "zh-chs" or "cht" or "zh-tw"))
            return false;

        string src = sourceLang.ToLowerInvariant();
        if (src is "en") return true;
        if (src is not ("auto" or "")) return false;

        // 自动检测时，若包含明显日文假名/韩文谚文，则拒绝误交给英中轻量模型
        for (int i = 0; i < sample.Length; i++)
        {
            char c = sample[i];
            if ((c >= '\u3040' && c <= '\u30FF') || (c >= '\uAC00' && c <= '\uD7AF'))
                return false;
        }
        return true;
    }
}
