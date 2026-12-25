#nullable enable

using ScreenCaptureTool.Core.Ai;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>本机神经网络背景修复精细度档位（按短边归一化工作画布，确保 1× 与 4× 同图耗时基本一致）。</summary>
public enum InpaintQuality
{
    /// <summary>极速：短边归一化 512px + 全局单次 LaMa + 纯色 2D 直出。</summary>
    Fast = 0,

    /// <summary>标准（推荐）：短边归一化 1024px + 自适应多尺度拼图 + 纯色 2D 直出 + 边界校色。</summary>
    Standard = 1,

    /// <summary>精修：短边归一化 1536px + 自适应多尺度拼图 + 空间渐变校色 + 局部颗粒还原。</summary>
    Ultra = 2,
}

/// <summary>本地离线翻译模型档位。</summary>
public enum LocalMtTier
{
    /// <summary>轻量包（Mozilla Bergamot / Firefox 离线引擎，约 151 MB 含 LaMa，支持中英双向互译）。</summary>
    Lite = 0,

    /// <summary>高精包（腾讯混元 Hy-MT3 1.25-bit TQ2_0，约 574 MB 含 LaMa，支持 102 语种）。</summary>
    Pro = 1,
}

/// <summary>
/// 翻译服务配置。由 <c>AppSettings</c> 填充，传入各翻译提供者。
/// </summary>
public sealed class TranslationConfig
{
    /// <summary>翻译服务商。设为 <see cref="TranslationProvider.None"/> 时禁用翻译功能。</summary>
    public TranslationProvider Provider { get; set; } = TranslationProvider.None;

    /// <summary>应用 ID（百度 APP ID / 有道应用 ID）。</summary>
    public string AppId { get; set; } = string.Empty;

    /// <summary>
    /// 第二把凭证。<b>按服务商含义不同，字段名 <c>SecretKey</c> 只是历史命名</b>：
    /// 有道＝智云控制台的「应用密钥」（参与 sha256 签名）；
    /// 百度＝翻译开放平台「APIKey 管理」签发的 <b>API Key</b>（作 <c>Authorization: Bearer</c>，文本与图片翻译共用这一把）。
    /// 两家的文本翻译与图片翻译都复用同一个字段，无需额外凭证。
    /// </summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>源语言代码（内部格式，默认 auto 自动检测）。</summary>
    public string SourceLanguage { get; set; } = TranslationLanguage.Auto;

    /// <summary>目标语言代码（内部格式，默认简体中文）。</summary>
    public string TargetLanguage { get; set; } = TranslationLanguage.ChineseSimplified;

    /// <summary>次级目标语言代码（内部格式，默认英语）。当检测到源语言与目标语言相同时自动切换为此语言。</summary>
    public string SecondaryTargetLanguage { get; set; } = TranslationLanguage.English;

    /// <summary>图片翻译的结果呈现模式。</summary>
    public TranslationMode Mode { get; set; } = TranslationMode.ImageToText;

    /// <summary>百度/有道图片翻译是否使用产商原厂云端图片翻译 API（false = 本机 OCR + 文本翻译 + LaMa 修复合成，true = 原厂云端按次接口）。</summary>
    public bool UseCloudImageTranslation { get; set; } = false;

    /// <summary>本机背景修复精细度档位（默认标准：短边归一化 1024px + 自适应多尺度拼图）。</summary>
    public InpaintQuality InpaintQuality { get; set; } = InpaintQuality.Standard;

    /// <summary>本地翻译模型档位（轻量包 / 高精包）。</summary>
    public LocalMtTier LocalTier { get; set; } = LocalMtTier.Pro;

    /// <summary>本地模型空闲自动释放时长（分钟）；-1 表示常驻内存不自动释放，0 表示翻译完立即退出释放内存，默认 3。</summary>
    public int LocalIdleUnloadMinutes { get; set; } = 3;

    /// <summary>消除与背景修复模型空闲自动释放时长（分钟）；-1 表示常驻内存，0 表示用完即释，默认 3。</summary>
    public int InpaintIdleUnloadMinutes { get; set; } = 3;

    /// <summary>AI 模型翻译协议。</summary>
    public AiProtocolType AiProtocol { get; set; } = AiProtocolType.OpenAI;

    /// <summary>AI 模型翻译 Base URL。</summary>
    public string AiBaseUrl { get; set; } = string.Empty;

    /// <summary>AI 模型翻译 API Key。</summary>
    public string AiApiKey { get; set; } = string.Empty;

    /// <summary>AI 模型翻译模型 ID。</summary>
    public string AiModel { get; set; } = string.Empty;

    /// <summary>AI 模型翻译服务商显示名。</summary>
    public string AiConfigName { get; set; } = string.Empty;

    /// <summary>AI 模型翻译是否关闭深度思考（默认 true，响应更快更省 Token）。</summary>
    public bool AiDisableThinking { get; set; } = true;

    /// <summary>HTTP 请求超时（毫秒），默认 30 秒。</summary>
    public int TimeoutMs { get; set; } = 30_000;

    /// <summary>Microsoft Bing Translator 与本地模型无需凭证；AI 模型要求已配置地址与模型；百度与有道要求各自的完整凭证。</summary>
    public bool IsValid =>
        Provider is TranslationProvider.Bing or TranslationProvider.Local
        || (Provider == TranslationProvider.Ai
            && !string.IsNullOrWhiteSpace(AiBaseUrl)
            && !string.IsNullOrWhiteSpace(AiModel))
        || (Provider is TranslationProvider.Baidu or TranslationProvider.Youdao
            && !string.IsNullOrWhiteSpace(AppId)
            && !string.IsNullOrWhiteSpace(SecretKey));
}
