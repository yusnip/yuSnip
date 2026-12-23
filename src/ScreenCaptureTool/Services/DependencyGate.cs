using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Deps;
using ScreenCaptureTool.Core.Translation;
using ScreenCaptureTool.Windows;

namespace ScreenCaptureTool.Services;

/// <summary>
/// OCR／抠图／录屏／本地翻译各功能入口共用的闸口：缺件就地居中开卡，并等到它就绪。
/// 下载由 <see cref="DependencyManager"/> 自己跑，本类只管把那张卡开在对的线程上——
/// 卡关掉下载照跑，再点同一功能重开即接上当前读数。
/// </summary>
public static class DependencyGate
{
    private static readonly Dictionary<string, DepProgressWindow> Cards = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>依赖的中文显示名（进度卡标题、设置页行名共用这一份）。</summary>
    public static string TitleOf(string id) => id switch
    {
        DepIds.Ocr => "OCR 识别引擎",
        DepIds.Matting => "智能抠图模型",
        DepIds.Inpaint => "图片修复模型",
        DepIds.MtLite => "本地翻译 · 轻量包",
        DepIds.MtPro => "本地翻译 · 高精包",
        DepIds.Ffmpeg => "FFmpeg 录屏引擎",
        _ => "运行组件",
    };

    /// <summary>本地模型检查结果：区分用户主动取消与可自动续跑的失败/去设置。</summary>
    public enum LocalMtEnsureOutcome
    {
        Ready = 0,
        Cancelled = 1,
        OpenedSettings = 2,
        Failed = 3,
    }

    /// <summary>
    /// 本地翻译就绪检查（返回 bool 兼容旧调用方）。
    /// </summary>
    public static async Task<bool> EnsureLocalMtAsync(AppSettings? settings = null)
        => await EnsureLocalMtWithOutcomeAsync(settings).ConfigureAwait(false) == LocalMtEnsureOutcome.Ready;

    /// <summary>
    /// 本地翻译就绪检查：优先当前档位；若当前未装但另一档已就绪，自动切换使用已装档位；
    /// 任一档就绪时都会隐式补齐 LaMa 背景修复模型（已存在则秒过）。
    /// 两档都未安装时：若用户已在设置页明确选过档位，则跳过选择窗直接下载对应组合包；否则弹出模型选择窗。
    /// </summary>
    public static async Task<LocalMtEnsureOutcome> EnsureLocalMtWithOutcomeAsync(AppSettings? settings = null)
    {
        settings ??= AppSettings.Current;
        bool preferLite = AppSettings.ParseTranslateLocalTier(settings.TranslateLocalTier) == LocalMtTier.Lite;
        string preferredId = preferLite ? DepIds.MtLite : DepIds.MtPro;
        string otherId = preferLite ? DepIds.MtPro : DepIds.MtLite;
        bool liteReady = BergamotService.Instance.IsModelAvailable || DependencyManager.IsReady(DepIds.MtLite);
        bool proReady = LocalMtProWorker.Instance.IsModelAvailable || DependencyManager.IsReady(DepIds.MtPro);

        if (preferLite && liteReady) return await EnsureLocalMtBundleOutcomeAsync(DepIds.MtLite).ConfigureAwait(false);
        if (!preferLite && proReady) return await EnsureLocalMtBundleOutcomeAsync(DepIds.MtPro).ConfigureAwait(false);

        // 仅在用户尚未显式指定档位时，自动沿用另一已装档位；若用户已在设置页明确切换，则绝不反向切回，直接下载用户选中的包
        if (!settings.TranslateLocalTierChosen)
        {
            if (preferLite && proReady)
            {
                settings.TranslateLocalTier = "Pro";
                settings.TranslateLocalTierChosen = true;
                settings.Save();
                return await EnsureLocalMtBundleOutcomeAsync(otherId).ConfigureAwait(false);
            }
            if (!preferLite && liteReady)
            {
                settings.TranslateLocalTier = "Lite";
                settings.TranslateLocalTierChosen = true;
                settings.Save();
                return await EnsureLocalMtBundleOutcomeAsync(otherId).ConfigureAwait(false);
            }
        }

        // 先尝试拉一次清单（不阻断弹窗）
        try { await DependencyManager.RefreshManifestAsync(false).ConfigureAwait(false); } catch { }

        // 已在设置页明确选过档位：不再重复弹选择窗，直接拉起对应组合包下载
        if (settings.TranslateLocalTierChosen)
            return await EnsureLocalMtBundleOutcomeAsync(preferredId).ConfigureAwait(false);

        var tcs = new TaskCompletionSource<LocalMtPickerResult>();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var picker = new LocalMtPickerWindow(preferLite);
            picker.Closed += (_, _) => tcs.TrySetResult(picker.Result);
            picker.Show();
            picker.Activate();
        });

        var choice = await tcs.Task.ConfigureAwait(false);
        if (choice == LocalMtPickerResult.OpenSettings)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { (Avalonia.Application.Current as App)?.OpenSettingsTranslate(); } catch { }
            });
            return LocalMtEnsureOutcome.OpenedSettings;
        }
        if (choice == LocalMtPickerResult.Cancel)
            return LocalMtEnsureOutcome.Cancelled;

        bool choosePro = choice == LocalMtPickerResult.DownloadPro;
        settings.TranslateLocalTier = choosePro ? "Pro" : "Lite";
        settings.TranslateLocalTierChosen = true;
        settings.Save();

        string depId = choosePro ? DepIds.MtPro : DepIds.MtLite;
        return await EnsureLocalMtBundleOutcomeAsync(depId).ConfigureAwait(false);
    }

    private static async Task<LocalMtEnsureOutcome> EnsureLocalMtBundleOutcomeAsync(string mtId)
    {
        if (await EnsureLocalMtBundleAsync(mtId).ConfigureAwait(false))
            return LocalMtEnsureOutcome.Ready;
        return DependencyManager.GetBundleSnapshot(mtId).State == DepState.Failed
            ? LocalMtEnsureOutcome.Failed
            : LocalMtEnsureOutcome.Cancelled;
    }

    /// <summary>本地翻译组合包入口：合并下载语言模型与隐式绑定的 LaMa 背景修复模型。</summary>
    public static async Task<bool> EnsureLocalMtBundleAsync(string mtId)
    {
        if (DependencyManager.IsLocalMtBundleReady(mtId)) return true;
        ShowCard(mtId);
        return await DependencyManager.EnsureLocalMtBundleAsync(mtId).ConfigureAwait(false);
    }

    /// <summary>功能入口用：已就绪立刻返回 true；缺件则开卡并等它落位（取消或失败返回 false）。</summary>
    public static async Task<bool> EnsureAsync(string id)
    {
        if (DependencyManager.IsReady(id)) return true;
        ShowCard(id);
        return await DependencyManager.EnsureReadyAsync(id).ConfigureAwait(false);
    }

    /// <summary>同步入口的兜底：开卡并把下载排上队，但不等——调用方本次照常拿到「未就绪」那句人话。</summary>
    public static void KickOff(string id)
    {
        ShowCard(id);
        _ = DependencyManager.EnsureReadyAsync(id);
    }

    /// <summary>开卡（同 id 已开着就只把它带到前台）。调用处可能不在 UI 线程，这里自己转。</summary>
    public static void ShowCard(string id)
    {
        void Open()
        {
            if (Cards.TryGetValue(id, out var existing))
            {
                try { existing.Activate(); } catch { }
                return;
            }
            var card = new DepProgressWindow(id);
            card.Closed += (_, _) => Cards.Remove(id);
            Cards[id] = card;
            card.Show();
        }

        if (Dispatcher.UIThread.CheckAccess()) Open();
        else Dispatcher.UIThread.Post(Open);
    }
}
