#nullable enable

using System;
using System.Text.RegularExpressions;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 非翻译符号 / 数字 / 账号 / 规格标识统一判定器（100% NativeAOT 安全）。
/// 图片翻译侧与文本分段翻译侧共用同一规则：命中项 0ms 原样透传，不耗费模型/API 额度且保留原图样式。
/// </summary>
public static class TranslationTextFilter
{
    private static readonly Regex UrlDomainRegex = new(
        @"^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.(com|net|org|cn|io|co|gov|edu|top|app|dev|ai|xyz|info|biz|me|uk|ng|us|jp|kr)(/\S*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EmailRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.Compiled);

    private static readonly Regex HandleRegex = new(
        @"^@[A-Za-z0-9._-]+$",
        RegexOptions.Compiled);

    private static readonly Regex NumericHashTagRegex = new(
        @"^#[0-9]+$",
        RegexOptions.Compiled);

    private static readonly Regex MultiplierOrUnitRegex = new(
        @"^(?:[×xX*]\s*\d+|\d+(?:[.,]\d+)?\s*(?:fps|px|pt|dp|sp|em|rem|ms|s|m|h|f|k|g|kb|mb|gb|tb|hz|khz|mhz|ghz|p|v|w|a|mm|cm|km|kg|ml|oz|lb)|v\d+(?:\.\d+)+|no\.\s*\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FileNameTokenRegex = new(
        @"\b[\w.-]+\.(?:jpg|jpeg|png|webp|gif|bmp|svg|psd|ai|pdf|mp4|mov|zip|exe|dll|json|xml|yaml|yml|ini|txt|md|cs|js|ts|py|cpp|h)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ShortcutTokenRegex = new(
        @"\b(?:Ctrl|Alt|Shift|Cmd|Win)\s*\+\s*[A-Za-z0-9]+\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SnakeCaseTokenRegex = new(
        @"\b[A-Za-z0-9]+(?:_[A-Za-z0-9]+)+\b",
        RegexOptions.Compiled);

    /// <summary>
    /// 判断文本是否已属于目标语言（用于图片翻译跳过擦除与重绘，像素级保留原生中文 UI、混排文件名/快捷键与单字图标误识）。
    /// </summary>
    public static bool IsAlreadyTargetLanguage(string? text, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (targetLang is not ("zh" or "cht")) return false;

        int cjk = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF'))
                cjk++;
        }
        if (cjk == 0) return false;

        string stripped = FileNameTokenRegex.Replace(text, " ");
        stripped = ShortcutTokenRegex.Replace(stripped, " ");
        stripped = SnakeCaseTokenRegex.Replace(stripped, " ");

        int remLatin = 0;
        for (int i = 0; i < stripped.Length; i++)
        {
            char c = stripped[i];
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
                remLatin++;
        }

        if (remLatin == 0) return true;
        return cjk >= 2 && cjk * 2 >= remLatin;
    }

    /// <summary>
    /// 判断文本是否为无需翻译、应原样透传的内容（如 ×5、1/13、7.07-7.10、@账号、URL、邮箱、纯数字符号等）。
    /// </summary>
    public static bool IsNonTranslatablePassthrough(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;

        string s = text.Trim();

        // 单字符 ASCII 符号/图标误识（如关闭按钮 "X"、信息图标 "i"、箭头 ">"）
        if (s.Length == 1 && s[0] < 128)
            return true;

        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return true;

        if (UrlDomainRegex.IsMatch(s) || EmailRegex.IsMatch(s) || HandleRegex.IsMatch(s) || NumericHashTagRegex.IsMatch(s))
            return true;

        bool hasLetter = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetter(s[i])) { hasLetter = true; break; }
        }
        if (!hasLetter)
            return true;

        if (MultiplierOrUnitRegex.IsMatch(s))
            return true;

        return false;
    }
}
