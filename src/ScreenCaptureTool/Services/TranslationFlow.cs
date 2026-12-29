using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Core.Deps;
using ScreenCaptureTool.Core.Translation;
using ScreenCaptureTool.Windows;

namespace ScreenCaptureTool.Services;

/// <summary>
/// 「图片到文本」的落地分流：OCR 得到原文后统一呼出极简浮窗，开启流式时逐段展示原译文对照。
/// 用户需要完整对照或编辑时，可双击浮窗空白处或点击右上角图标升级到编辑窗口。
/// 同时负责登记被组件下载失败 / 去设置切换引擎中断的待翻译任务，就绪后自动续跑。
/// </summary>
public static class TranslationFlow
{
    private enum PendingKind { None, StickerImage, OcrText }

    private sealed class PendingTask
    {
        public PendingKind Kind;
        public WeakReference<StickerWindow>? Sticker;
        public System.Drawing.Bitmap? BitmapCopy;
        public PixelRect Anchor;
        public DateTime CreatedUtc;
    }

    private static readonly object PendingSync = new();
    private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(15);
    private static PendingTask? _pending;
    private static bool _depSubscribed;

    private static void EnsureDepSubscription()
    {
        lock (PendingSync)
        {
            if (_depSubscribed) return;
            _depSubscribed = true;
            DependencyManager.Changed += OnDependencyChangedForResume;
        }
    }

    private static void OnDependencyChangedForResume(string id)
    {
        if (id is not (DepIds.Ocr or DepIds.Inpaint or DepIds.MtLite or DepIds.MtPro)) return;
        if (DependencyManager.Get(id).State != DepState.Ready) return;
        TryResumePendingIfReady();
    }

    public static void RegisterPendingStickerResume(StickerWindow sticker)
    {
        EnsureDepSubscription();
        PendingTask? old;
        lock (PendingSync)
        {
            old = _pending;
            _pending = new PendingTask
            {
                Kind = PendingKind.StickerImage,
                Sticker = new WeakReference<StickerWindow>(sticker),
                CreatedUtc = DateTime.UtcNow,
            };
        }
        DisposePendingBitmap(old);
    }

    public static void RegisterPendingTextResume(System.Drawing.Bitmap bitmapCopy, PixelRect anchor)
    {
        EnsureDepSubscription();
        PendingTask? old;
        lock (PendingSync)
        {
            old = _pending;
            _pending = new PendingTask
            {
                Kind = PendingKind.OcrText,
                BitmapCopy = bitmapCopy,
                Anchor = anchor,
                CreatedUtc = DateTime.UtcNow,
            };
        }
        DisposePendingBitmap(old);
    }

    public static void ClearPendingResume()
    {
        PendingTask? old;
        lock (PendingSync)
        {
            old = _pending;
            _pending = null;
        }
        DisposePendingBitmap(old);
    }

    private static void DisposePendingBitmap(PendingTask? task)
    {
        try { task?.BitmapCopy?.Dispose(); } catch { }
    }

    /// <summary>组件下载完成或用户从设置切回可用引擎后，自动续跑被中断的翻译任务。</summary>
    public static void TryResumePendingIfReady()
    {
        PendingTask? candidate;
        lock (PendingSync)
        {
            candidate = _pending;
            if (candidate == null) return;
            if (DateTime.UtcNow - candidate.CreatedUtc > PendingTtl)
            {
                _pending = null;
                DisposePendingBitmap(candidate);
                return;
            }
        }

        var settings = AppSettings.Current;
        var config = settings.ToTranslationConfig();
        if (!config.IsValid) return;

        bool ocrReady = DependencyManager.IsReady(DepIds.Ocr);
        string activeMtId = AppSettings.ParseTranslateLocalTier(settings.TranslateLocalTier) == LocalMtTier.Lite
            ? DepIds.MtLite
            : DepIds.MtPro;
        bool ready = config.Provider switch
        {
            TranslationProvider.Local => ocrReady && DependencyManager.IsLocalMtBundleReady(activeMtId),
            TranslationProvider.Bing =>
                ocrReady && (candidate.Kind == PendingKind.OcrText || DependencyManager.IsInpaintAvailable()),
            TranslationProvider.Ai =>
                ocrReady && (candidate.Kind == PendingKind.OcrText || DependencyManager.IsInpaintAvailable()),
            TranslationProvider.Baidu or TranslationProvider.Youdao =>
                config.UseCloudImageTranslation
                    ? (candidate.Kind == PendingKind.StickerImage || ocrReady)
                    : (ocrReady && (candidate.Kind == PendingKind.OcrText || DependencyManager.IsInpaintAvailable())),
            _ => false,
        };
        if (!ready) return;

        // 原子取出，避免重复触发
        lock (PendingSync)
        {
            if (!ReferenceEquals(_pending, candidate)) return;
            _pending = null;
        }

        if (candidate.Kind == PendingKind.StickerImage)
        {
            if (candidate.Sticker != null && candidate.Sticker.TryGetTarget(out var sticker) && !sticker.IsClosed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (sticker.IsClosed) return;
                    StickerToastWindow.ShowAtTop("组件已就绪，正在继续上次翻译…");
                    sticker.TryRestartPendingTranslation();
                }, DispatcherPriority.Background);
            }
            return;
        }

        if (candidate.Kind == PendingKind.OcrText && candidate.BitmapCopy != null)
        {
            var bmp = candidate.BitmapCopy;
            var anchor = candidate.Anchor;
            Dispatcher.UIThread.Post(() => StickerToastWindow.ShowAtTop("组件已就绪，正在继续上次翻译…"));
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunOcrAndDispatchAsync(bmp, AppSettings.Current, anchor).ConfigureAwait(false);
                }
                finally
                {
                    try { bmp.Dispose(); } catch { }
                }
            });
        }
    }

    /// <summary>百度/有道可选「本机合成」（默认：OCR + 批量文本翻译 + LaMa 修复重排）或「云端原厂」（产商图片 API）；微软与本地模型固定走本机合成。</summary>
    public static async Task<ImageTranslationResult> TranslateImageAsync(TranslationService translator, byte[] png,
        CancellationToken ct = default)
        => await TranslateImageAsync(translator, png, null, null, ct).ConfigureAwait(false);

    /// <summary>带可选宿主贴图与阶段文案回调的重载：下载失败或去设置切换引擎时会登记续跑任务。</summary>
    public static async Task<ImageTranslationResult> TranslateImageAsync(TranslationService translator, byte[] png,
        StickerWindow? ownerSticker, Action<string>? onStageStatus, CancellationToken ct = default,
        System.Collections.Generic.IReadOnlyList<OcrLineRegion>? precomputedOcrLines = null,
        System.Collections.Generic.IReadOnlyDictionary<string, string>? precomputedTranslations = null,
        System.Collections.Generic.IReadOnlyList<PrecomputedImageParagraph>? precomputedParagraphs = null,
        Action<ProgressiveImageFrame>? onProgressiveFrame = null)
    {
        if (translator.Config.Provider is TranslationProvider.Baidu or TranslationProvider.Youdao
            && translator.Config.UseCloudImageTranslation)
            return await translator.TranslateImageAsync(png, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (!DependencyManager.IsReady(DepIds.Ocr))
        {
            onStageStatus?.Invoke("正在准备 OCR 组件…");
            if (!await DependencyGate.EnsureAsync(DepIds.Ocr).ConfigureAwait(false))
            {
                if (ownerSticker != null && DependencyManager.Get(DepIds.Ocr).State == DepState.Failed)
                {
                    RegisterPendingStickerResume(ownerSticker);
                    return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "OCR 组件下载未完成；重试下载成功后将自动继续翻译");
                }
                ClearPendingResume();
                return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "OCR 组件尚未就绪，已取消图片翻译");
            }
            onStageStatus?.Invoke("翻译中…");
        }
        ct.ThrowIfCancellationRequested();

        TranslationService activeTranslator = translator;
        if (translator.Config.Provider == TranslationProvider.Local)
        {
            var requestedTier = translator.Config.LocalTier;
            string preferredMtId = requestedTier == LocalMtTier.Lite ? DepIds.MtLite : DepIds.MtPro;
            var globalTier = AppSettings.ParseTranslateLocalTier(AppSettings.Current.TranslateLocalTier);
            if (DependencyManager.IsLocalMtBundleReady(preferredMtId))
            {
                // 当前请求档位已就绪（含窗口内临时切换引擎对比场景）：直接使用调用方 config，不覆盖为全局档位
                activeTranslator = translator;
            }
            else if (requestedTier != globalTier)
            {
                onStageStatus?.Invoke("正在准备翻译模型…");
                if (!await DependencyGate.EnsureLocalMtBundleAsync(preferredMtId).ConfigureAwait(false))
                {
                    if (ownerSticker != null && DependencyManager.GetBundleSnapshot(preferredMtId).State == DepState.Failed)
                    {
                        RegisterPendingStickerResume(ownerSticker);
                        return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "模型下载未完成；重试下载成功后将自动继续翻译");
                    }
                    ClearPendingResume();
                    return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "已取消模型下载");
                }
                onStageStatus?.Invoke("翻译中…");
                ct.ThrowIfCancellationRequested();
                activeTranslator = translator;
            }
            else
            {
                onStageStatus?.Invoke("正在准备翻译模型…");
                var outcome = await DependencyGate.EnsureLocalMtWithOutcomeAsync(AppSettings.Current).ConfigureAwait(false);
                if (outcome != DependencyGate.LocalMtEnsureOutcome.Ready)
                {
                    if (ownerSticker != null && outcome is DependencyGate.LocalMtEnsureOutcome.OpenedSettings or DependencyGate.LocalMtEnsureOutcome.Failed)
                    {
                        RegisterPendingStickerResume(ownerSticker);
                        return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown,
                            outcome == DependencyGate.LocalMtEnsureOutcome.OpenedSettings
                                ? "已保留待翻译任务，切换引擎后将自动继续"
                                : "模型下载未完成；重试下载成功后将自动继续翻译");
                    }
                    ClearPendingResume();
                    return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "已取消模型下载");
                }
                onStageStatus?.Invoke("翻译中…");
                ct.ThrowIfCancellationRequested();
                // 用户刚选完模型包或自动切换后，保留原请求的引擎与语种覆盖，仅刷新最新档位与凭据
                var refreshed = AppSettings.Current.ToTranslationConfig();
                refreshed.Provider = translator.Config.Provider;
                refreshed.SourceLanguage = translator.Config.SourceLanguage;
                refreshed.TargetLanguage = translator.Config.TargetLanguage;
                refreshed.SecondaryTargetLanguage = translator.Config.SecondaryTargetLanguage;
                activeTranslator = new TranslationService(refreshed);
            }
        }
        else
        {
            // 免密钥在线引擎的图片翻译复用本机 LaMa 无痕背景修复
            if (!NeuralInpaintingService.Instance.IsModelAvailable)
            {
                onStageStatus?.Invoke("正在准备修复组件…");
                if (!await DependencyGate.EnsureAsync(DepIds.Inpaint).ConfigureAwait(false))
                {
                    if (ownerSticker != null && DependencyManager.Get(DepIds.Inpaint).State == DepState.Failed)
                    {
                        RegisterPendingStickerResume(ownerSticker);
                        return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "背景修复组件下载未完成；重试下载成功后将自动继续翻译");
                    }
                    ClearPendingResume();
                    return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "已取消背景修复组件下载");
                }
                onStageStatus?.Invoke("翻译中…");
            }
            ct.ThrowIfCancellationRequested();
        }
        // 消除与背景修复模型必须就绪，不静默退化为纯色块回填
        if (!NeuralInpaintingService.Instance.IsModelAvailable)
            return ImageTranslationResult.Fail(ImageTranslationFailure.Unknown, "背景修复模型未就绪，请重试下载");
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => LocalImageTranslation.TranslateAsync(png, activeTranslator,
            bitmap => CaptureSession.GetSharedOcrService().ExtractLinesWithBoxesAsync(bitmap), ct, precomputedOcrLines, precomputedTranslations, precomputedParagraphs, onProgressiveFrame,
            recognizeWithDetCallback: (bitmap, onDet) => CaptureSession.GetSharedOcrService().ExtractLinesWithBoxesAsync(bitmap, onDet)), ct).ConfigureAwait(false);
    }

    /// <summary>历史分流常量（已废弃）：已取消超过 400 字强制开编辑主窗口的限制，所有文本均统一出浮窗。</summary>
    [Obsolete("已取消 400 字限制，文本统一出极简浮窗并写入剪贴板，由用户自主决定是否升级到编辑窗口。")]
    public const int MiniWindowMaxChars = 400;

    /// <summary>引擎显示名（浮窗与编辑窗口共用，避免两处各写一份）。</summary>
    public static string GetEngineName(TranslationConfig config)
    {
        return config.Provider switch
        {
            TranslationProvider.Bing => "微软翻译",
            TranslationProvider.Ai => string.IsNullOrWhiteSpace(config.AiModel) ? "AI 模型" : $"AI · {config.AiModel}",
            TranslationProvider.Baidu => "百度翻译 API",
            TranslationProvider.Youdao => "有道智云 API",
            TranslationProvider.Local => config.LocalTier == LocalMtTier.Lite ? "Mozilla Bergamot" : "混元 Hy-MT3",
            _ => string.Empty
        };
    }

    /// <summary>
    /// OCR 行级结果拼接为完整原文（多行以换行分隔）。
    /// </summary>
    public static string JoinOcrLines(System.Collections.Generic.List<OcrLineRegion> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line.Text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 分流入口（UI 线程调用）：统一出极简浮窗（锚定截图选区或贴图），
    /// 按设置逐段显示对照，全部完成后自动写入剪贴板；完成后可通过浮窗升级到编辑主窗口。
    /// </summary>
    public static void DispatchOcrText(string? sourceText, AppSettings settings, PixelRect anchor,
        byte[]? sourceImagePng = null,
        System.Collections.Generic.IReadOnlyList<OcrLineRegion>? ocrLines = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourceText))
            {
                StickerToastWindow.ShowAtTop("未识别到文字");
                return;
            }

            // 前置校验：没配密钥就别开窗，两条入口统一只弹一句提示（开窗只会让用户看见一个报错的空壳）
            if (!settings.ToTranslationConfig().IsValid)
            {
                StickerToastWindow.ShowAtTop("当前翻译引擎尚未完成配置，请在「设置 → OCR 与翻译」中检查引擎与密钥配置");
                return;
            }

            if (string.Equals(
                    AppSettings.NormalizeTranslateMiniWindowPosition(settings.TranslateMiniWindowPosition),
                    AppSettings.TranslateMiniWindowPosDisabled,
                    StringComparison.OrdinalIgnoreCase))
            {
                OpenEditor(sourceText, settings, sourceImagePng, ocrLines);
                return;
            }

            TranslateMiniWindow.ShowForText(sourceText, settings, anchor, sourceImagePng, ocrLines);
        }
        catch (Exception ex)
        {
            AppLogger.Error("TranslationFlow.DispatchOcrText 异常", ex);
            StickerToastWindow.ShowAtTop("翻译失败：" + ex.Message);
        }
    }

    /// <summary>直接打开编辑窗口并翻译（长文本、关闭极简浮窗，或有原文无译文的升级场景）。</summary>
    public static void OpenEditor(string sourceText, AppSettings settings,
        byte[]? sourceImagePng = null,
        System.Collections.Generic.IReadOnlyList<OcrLineRegion>? ocrLines = null)
    {
        if (sourceImagePng is { Length: > 0 } || ocrLines is { Count: > 0 })
        {
            var config = settings.ToTranslationConfig();
            var (_, effTgt, switched, detected) = LanguageDetector.ResolveLanguages(
                sourceText, config.SourceLanguage, config.TargetLanguage, config.SecondaryTargetLanguage);
            var initial = new TranslationResult
            {
                SourceText = sourceText,
                TargetText = string.Empty,
                SourceLanguage = config.SourceLanguage,
                TargetLanguage = switched ? effTgt : config.TargetLanguage,
                DetectedSourceLanguage = detected == TranslationLanguage.Auto ? null : detected,
                Engine = GetEngineName(config),
                SourceImagePng = sourceImagePng,
                OcrLines = ocrLines,
            };
            var editor = TranslationResultWindow.FromResult(initial, settings);
            editor.Show();
            editor.Activate();
            return;
        }

        var win = TranslationResultWindow.ForText(sourceText, settings);
        win.Show();
        win.Activate();
    }

    /// <summary>
    /// 后台执行 OCR 后分流，供截图会话与贴图窗口共用（需在非 UI 线程调用）。
    /// </summary>
    /// <param name="bitmap">待识别位图，所有权归调用方（本方法内部会自行复制一份）。</param>
    /// <param name="settings">应用设置。</param>
    /// <param name="anchor">定位锚点：截图选区或贴图的屏幕像素矩形。</param>
    public static Task RunOcrAndDispatchAsync(System.Drawing.Bitmap bitmap, AppSettings settings, PixelRect anchor)
    {
        return Task.Run(async () =>
        {
            System.Drawing.Bitmap? copy = null;
            try
            {
                // 复制一份供后台使用，避免与 UI 线程持有的位图争用
                copy = new System.Drawing.Bitmap(bitmap);
                // 缺 OCR 模型：居中开卡就地下载，下完自动续跑翻译
                if (!await DependencyGate.EnsureAsync(DepIds.Ocr).ConfigureAwait(false))
                {
                    if (DependencyManager.Get(DepIds.Ocr).State == DepState.Failed)
                    {
                        RegisterPendingTextResume(new System.Drawing.Bitmap(copy), anchor);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            StickerToastWindow.ShowAtTop("OCR 组件下载未完成；重试下载成功后将自动继续翻译"));
                    }
                    else
                    {
                        ClearPendingResume();
                    }
                    return;
                }
                // 若使用本地翻译且未安装任一模型包，引导选择下载，下完自动续跑翻译；失败或去设置时登记续跑任务
                if (settings.ToTranslationConfig().Provider == TranslationProvider.Local)
                {
                    var outcome = await DependencyGate.EnsureLocalMtWithOutcomeAsync(settings).ConfigureAwait(false);
                    if (outcome != DependencyGate.LocalMtEnsureOutcome.Ready)
                    {
                        if (outcome is DependencyGate.LocalMtEnsureOutcome.OpenedSettings or DependencyGate.LocalMtEnsureOutcome.Failed)
                        {
                            RegisterPendingTextResume(new System.Drawing.Bitmap(copy), anchor);
                            string tip = outcome == DependencyGate.LocalMtEnsureOutcome.OpenedSettings
                                ? "已保留待翻译任务，切换引擎后将自动继续"
                                : "模型下载未完成；重试下载成功后将自动继续翻译";
                            await Dispatcher.UIThread.InvokeAsync(() => StickerToastWindow.ShowAtTop(tip));
                        }
                        else
                        {
                            ClearPendingResume();
                        }
                        return;
                    }
                    settings = AppSettings.Current;
                    if (AppSettings.ParseTranslateLocalTier(settings.TranslateLocalTier) == LocalMtTier.Pro)
                        LocalMtProWorker.Instance.PrewarmAsync(settings.TranslateLocalIdleMinutes);
                }
                var ocrLines = await CaptureSession.GetSharedOcrService()
                    .ExtractLinesWithBoxesAsync(copy).ConfigureAwait(false);

                byte[]? sourceImagePng = null;
                if (ocrLines.Count > 0)
                {
                    try
                    {
                        using var ms = new System.IO.MemoryStream();
                        copy.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        sourceImagePng = ms.ToArray();
                    }
                    catch { }
                }

                string sourceText = ocrLines.Count == 0 ? string.Empty : JoinOcrLines(ocrLines);
                await Dispatcher.UIThread.InvokeAsync(() => DispatchOcrText(sourceText, settings, anchor, sourceImagePng, ocrLines));
            }
            catch (Exception ex)
            {
                AppLogger.Error("TranslationFlow 后台 OCR 异常", ex);
                await Dispatcher.UIThread.InvokeAsync(() => StickerToastWindow.ShowAtTop("识别失败：" + ex.Message));
            }
            finally
            {
                try { copy?.Dispose(); } catch { }
            }
        });
    }
}
