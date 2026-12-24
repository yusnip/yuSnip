#nullable enable

using System;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>单次翻译产生的语义单元（句子或独立标签），携带所属段落索引与覆盖的 OCR 框索引。</summary>
public sealed record TranslatedUnit(string Source, string Target, int ParagraphIndex, int[] BoxIndices);

/// <summary>
/// 一次翻译的完整结果。极简浮窗与编辑主窗口共享同一份实例，
/// 避免两窗口各自持有一份数据导致升级时译文对不上。
/// </summary>
public sealed class TranslationResult
{
    /// <summary>原文（完整，不受浮窗单行截断影响）。</summary>
    public string SourceText { get; set; } = string.Empty;

    /// <summary>译文；未成功时为空。</summary>
    public string TargetText { get; set; } = string.Empty;
    /// <summary>本次翻译响应自带的对应范围，浮窗升级时原样复用，开关联动不请求翻译。</summary>
    public System.Collections.Generic.IReadOnlyList<TranslationTextPair> Pairs { get; set; } = System.Array.Empty<TranslationTextPair>();

    /// <summary>已译好的语义单元列表（迷你窗 → 编辑窗 0ms 共享，「分行/逐句 ↔ 合并」零重翻切换）。</summary>
    public System.Collections.Generic.IReadOnlyList<TranslatedUnit> Units { get; set; } = System.Array.Empty<TranslatedUnit>();

    /// <summary>按 ParagraphIndex 将语义单元聚合为自然段（纯内存 O(n) 操作，零模型调用）。</summary>
    public static System.Collections.Generic.List<(string Source, string Target, int[] BoxIndices)> GroupUnitsIntoParagraphs(
        System.Collections.Generic.IReadOnlyList<TranslatedUnit> units)
    {
        var result = new System.Collections.Generic.List<(string, string, int[])>();
        if (units == null || units.Count == 0) return result;

        int i = 0;
        while (i < units.Count)
        {
            int pIdx = units[i].ParagraphIndex;
            var srcSb = new System.Text.StringBuilder();
            var tgtSb = new System.Text.StringBuilder();
            var boxes = new System.Collections.Generic.List<int>();

            while (i < units.Count && units[i].ParagraphIndex == pIdx)
            {
                var u = units[i++];
                AppendSmart(srcSb, u.Source);
                if (!string.IsNullOrWhiteSpace(u.Target))
                    AppendSmart(tgtSb, u.Target);
                if (u.BoxIndices is { Length: > 0 })
                {
                    foreach (int b in u.BoxIndices)
                        if (!boxes.Contains(b)) boxes.Add(b);
                }
            }
            boxes.Sort();
            result.Add((srcSb.ToString(), tgtSb.ToString(), boxes.ToArray()));
        }
        return result;
    }

    private static void AppendSmart(System.Text.StringBuilder sb, string part)
    {
        string trimmed = (part ?? string.Empty).Trim();
        if (trimmed.Length == 0) return;
        if (sb.Length == 0) { sb.Append(trimmed); return; }
        char last = sb[^1];
        char first = trimmed[0];
        bool cjkSide = IsCjkOrPunct(last) || IsCjkOrPunct(first);
        if (!cjkSide && last != ' ')
            sb.Append(' ');
        sb.Append(trimmed);
    }

    private static bool IsCjkOrPunct(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3000' && c <= '\u303F') ||
        (c >= '\uFF00' && c <= '\uFFEF') ||
        c is '。' or '！' or '？' or '；' or '，' or '、' or '：' or '”' or '“' or '’' or '‘' or '）' or '（';

    /// <summary>截图翻译来源的原图 PNG 字节（可选，纯文本翻译时为 null）。</summary>
    public byte[]? SourceImagePng { get; set; }

    /// <summary>按需生成的原位翻译成品图 PNG 字节缓存（可选）。</summary>
    public byte[]? TranslatedImagePng { get; set; }

    /// <summary>OCR 行级框列表（原图像素坐标），用于新版翻译窗口的图文联动与逐行对照。</summary>
    public System.Collections.Generic.IReadOnlyList<ScreenCaptureTool.Core.Capture.OcrLineRegion>? OcrLines { get; set; }

    /// <summary>源语言内部代码（auto 表示自动检测）。</summary>
    public string SourceLanguage { get; set; } = TranslationLanguage.Auto;

    /// <summary>目标语言内部代码。</summary>
    public string TargetLanguage { get; set; } = TranslationLanguage.ChineseSimplified;

    /// <summary>API 实际检测到的源语言代码（用于回显）。</summary>
    public string? DetectedSourceLanguage { get; set; }

    /// <summary>引擎显示名（如「百度翻译」「有道翻译」）。</summary>
    public string Engine { get; set; } = string.Empty;

    /// <summary>翻译耗时（秒）；用于状态栏回显。</summary>
    public double ElapsedSeconds { get; set; }

    /// <summary>结果产生时间。</summary>
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>错误码；为空表示成功。</summary>
    public string? ErrorCode { get; set; }

    /// <summary>错误描述。</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>是否翻译成功。</summary>
    public bool Success => string.IsNullOrEmpty(ErrorCode);

    /// <summary>构造一次成功的结果。</summary>
    public static TranslationResult Ok(string sourceText, string targetText, string sourceLang,
        string targetLang, string? detectedLang, string engine, double elapsedSeconds,
        System.Collections.Generic.IReadOnlyList<TranslationTextPair>? pairs = null) => new()
    {
        SourceText = sourceText,
        TargetText = targetText,
        Pairs = pairs ?? System.Array.Empty<TranslationTextPair>(),
        SourceLanguage = sourceLang,
        TargetLanguage = targetLang,
        DetectedSourceLanguage = detectedLang,
        Engine = engine,
        ElapsedSeconds = elapsedSeconds,
        CreatedAt = DateTime.Now
    };

    /// <summary>构造一次失败的结果（原文保留，便于重试）。</summary>
    public static TranslationResult Fail(string sourceText, string sourceLang, string targetLang,
        string engine, string errorCode, string errorMessage) => new()
    {
        SourceText = sourceText,
        SourceLanguage = sourceLang,
        TargetLanguage = targetLang,
        Engine = engine,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage,
        CreatedAt = DateTime.Now
    };
}
