#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 统一本地翻译提供者：根据用户所选档位路由至「高精包（腾讯混元 Hy-MT3 · 102 语种）」或「轻量包（Mozilla Bergamot · 中英双向）」。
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
        if (LocalMtProWorker.Instance.IsModelAvailable || BergamotService.Instance.IsModelAvailable)
            return Task.FromResult<(bool, string?)>((true, null));
        return Task.FromResult<(bool, string?)>((false, "尚未下载本地翻译模型，请先下载轻量包或高精包"));
    }

    public LocalMtTier ResolveEffectiveTier()
    {
        bool proReady = LocalMtProWorker.Instance.IsModelAvailable;
        bool liteReady = BergamotService.Instance.IsModelAvailable;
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
            if (!BergamotService.Instance.IsModelAvailable)
                return TextTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地翻译模型，请先下载轻量包或高精包");
            return await BergamotService.Instance.TranslateTextAsync(
                text, sourceLang, targetLang, _config.LocalIdleUnloadMinutes, ct).ConfigureAwait(false);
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
            if (!BergamotService.Instance.IsModelAvailable)
                return TextSegmentsTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地翻译模型，请先下载轻量包或高精包");
            return await BergamotService.Instance.TranslateBatchAsync(
                segments, sourceLang, targetLang, _config.LocalIdleUnloadMinutes, ct).ConfigureAwait(false);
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
}
