#nullable enable

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 翻译服务提供者。
/// </summary>
public enum TranslationProvider
{
    /// <summary>未配置（禁用翻译功能）。</summary>
    None = 0,

    /// <summary>百度翻译开放平台。</summary>
    Baidu = 1,

    /// <summary>有道智云。</summary>
    Youdao = 2,

    /// <summary>本地离线模型（Mozilla Bergamot 中英互译 / 腾讯混元 Hy-MT3 102 语种）。</summary>
    Local = 3,

    /// <summary>Microsoft Bing Translator（国内直连，免密钥）。</summary>
    Bing = 4,

    /// <summary>Bilibili Index-Translate（35B 翻译模型，国内直连，免密钥，支持流式输出）。</summary>
    BilibiliIndex = 5,
}
