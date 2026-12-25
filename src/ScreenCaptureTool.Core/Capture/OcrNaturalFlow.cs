using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ScreenCaptureTool.Core.Translation;

namespace ScreenCaptureTool.Core.Capture;

/// <summary>
/// OCR 启发式自然语句流与智能段落换行重排器。
/// </summary>
public static class OcrNaturalFlow
{
    private static readonly Regex ClosePunctHeadRegex = new(@"^[，。！？；：、）》”』】\],.!?;:\)]", RegexOptions.Compiled);
    private static readonly Regex BulletMarkerHeadRegex = new(@"^\s*(?:[•·▪‣◦●]\s*|[-–—*]\s+)", RegexOptions.Compiled);
    private static readonly Regex StandaloneOrderedMarkerRegex = new(@"^\d{1,3}[.)、．]$", RegexOptions.Compiled);
    private static readonly Regex OrderedMarkerHeadRegex = new(@"^\s*(?:\d{1,3}[.)、。．](?!\d)|[（(][一二三四五六七八九十百\d]+[）)]|[一二三四五六七八九十]+[、.．]|\[\d{1,3}\]|【\d{1,3}】|[①-⑳])\s*", RegexOptions.Compiled);
    private static readonly Regex HyphenTailRegex = new(@"[A-Za-z]-$", RegexOptions.Compiled);
    private static readonly Regex LowerHeadRegex = new(@"^[a-z]", RegexOptions.Compiled);
    private static readonly Regex CjkToAlnumRegex = new(@"([一-龥])([A-Za-z0-9@#$])", RegexOptions.Compiled);
    private static readonly Regex AlnumToCjkRegex = new(@"([A-Za-z0-9%)])([一-龥])", RegexOptions.Compiled);
    private static readonly HashSet<string> CommonAbbrs = new(StringComparer.OrdinalIgnoreCase) { "mr.", "mrs.", "ms.", "dr.", "prof.", "vs.", "etc.", "e.g.", "i.e.", "no.", "fig.", "inc.", "co.", "ltd." };

    public static string FormatNaturalText(IReadOnlyList<OcrResultBox>? boxes)
    {
        var paragraphs = FormatNaturalParagraphs(boxes);
        return paragraphs.Count == 0 ? string.Empty : string.Join("\n", paragraphs);
    }

    public readonly record struct OcrParagraphGroup(string Text, int[] BoxIndices);

    /// <summary>语义单元（UI 行或自然段内的完整句子）：关联所属段落号与覆盖的原始 OCR 框索引。</summary>
    public readonly record struct OcrSemanticUnit(string Text, int ParagraphIndex, int[] BoxIndices);

    /// <summary>
    /// 按视觉行距与句末规则将 OCR 物理行框合并为自然段落列表（供合并双语视图按段对照）。
    /// </summary>
    public static List<string> FormatNaturalParagraphs(IReadOnlyList<OcrResultBox>? boxes)
    {
        return FormatNaturalParagraphGroups(boxes).Select(g => g.Text).ToList();
    }

    /// <summary>
    /// 将 OCR 行框构建为「语义单元（完整句子/独立标签）↔ 段落索引 ↔ OCR 框索引」统一底座。
    /// </summary>
    public static List<OcrSemanticUnit> BuildSemanticUnits(IReadOnlyList<OcrResultBox>? boxes)
    {
        var result = new List<OcrSemanticUnit>();
        if (boxes == null || boxes.Count == 0) return result;

        var validBoxes = new List<OcrResultBox>(boxes.Count);
        var origIndices = new List<int>(boxes.Count);
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            if (string.IsNullOrWhiteSpace(b.Text)) continue;
            string trimmed = b.Text.Trim();
            if (trimmed.Length == 1 && trimmed[0] < 128 && b.Score < 0.72f) continue;
            validBoxes.Add(b);
            origIndices.Add(b.LineIndex >= 0 ? b.LineIndex : i);
        }
        if (validBoxes.Count == 0) return result;
        if (validBoxes.Count == 1)
        {
            string single = JoinParagraphLines(new[] { validBoxes[0].Text });
            if (!string.IsNullOrWhiteSpace(single))
                result.Add(new OcrSemanticUnit(single, 0, new[] { origIndices[0] }));
            return result;
        }

        float medH = CalculateMedianHeight(validBoxes);
        ReorderTiltedRuns(validBoxes, origIndices, medH);
        float medGap = CalculateMedianGap(validBoxes, medH);
        var paragraphs = GroupBoxesIntoParagraphs(validBoxes, medH, medGap);

        int cursor = 0;
        int paraIdx = 0;
        foreach (var para in paragraphs)
        {
            if (para.Count == 0) continue;
            var paraBoxIndices = new int[para.Count];
            var paraTexts = new List<string>(para.Count);
            for (int k = 0; k < para.Count; k++)
            {
                paraBoxIndices[k] = origIndices[cursor++];
                paraTexts.Add(para[k].Text);
            }

            if (para.Count == 1)
            {
                string single = JoinParagraphLines(paraTexts);
                if (!string.IsNullOrWhiteSpace(single))
                    result.Add(new OcrSemanticUnit(single, paraIdx++, new[] { paraBoxIndices[0] }));
                continue;
            }

            // 多行自然段：同步记录每个物理行在拼合串中的字符区间，再按完整句末切分并映射覆盖的 OCR 框
            string joined = JoinParagraphLinesWithSpans(paraTexts, paraBoxIndices, out var lineSpans);
            if (string.IsNullOrWhiteSpace(joined)) continue;

            var sentences = SplitParagraphIntoSentenceSpans(joined);
            if (sentences.Count <= 1)
            {
                result.Add(new OcrSemanticUnit(joined, paraIdx++, paraBoxIndices));
                continue;
            }

            foreach (var (sStart, sLen) in sentences)
            {
                int sEnd = sStart + sLen;
                string sentence = joined.Substring(sStart, sLen).Trim();
                if (string.IsNullOrWhiteSpace(sentence)) continue;

                var hitBoxes = new List<int>();
                for (int k = 0; k < lineSpans.Count; k++)
                {
                    var ls = lineSpans[k];
                    if (ls.End > sStart && ls.Start < sEnd)
                    {
                        if (!hitBoxes.Contains(ls.BoxIndex))
                            hitBoxes.Add(ls.BoxIndex);
                    }
                }
                if (hitBoxes.Count == 0)
                    hitBoxes.Add(paraBoxIndices[0]);
                hitBoxes.Sort();
                result.Add(new OcrSemanticUnit(sentence, paraIdx, hitBoxes.ToArray()));
            }
            paraIdx++;
        }

        return MergeStandaloneOrderedMarkers(result);
    }

    private static List<OcrSemanticUnit> MergeStandaloneOrderedMarkers(List<OcrSemanticUnit> units)
    {
        if (units.Count < 2) return units;
        var merged = new List<OcrSemanticUnit>(units.Count);
        int paraIdx = 0;
        int prevOrigPara = int.MinValue;
        for (int i = 0; i < units.Count; i++)
        {
            var cur = units[i];
            string curTrim = cur.Text.Trim();
            if (i + 1 < units.Count
                && StandaloneOrderedMarkerRegex.IsMatch(curTrim)
                && !OrderedMarkerHeadRegex.IsMatch(units[i + 1].Text.TrimStart()))
            {
                var next = units[++i];
                var boxSet = new List<int>(cur.BoxIndices.Length + next.BoxIndices.Length);
                foreach (var idx in cur.BoxIndices) if (!boxSet.Contains(idx)) boxSet.Add(idx);
                foreach (var idx in next.BoxIndices) if (!boxSet.Contains(idx)) boxSet.Add(idx);
                boxSet.Sort();
                if (next.ParagraphIndex != prevOrigPara && merged.Count > 0) paraIdx++;
                prevOrigPara = next.ParagraphIndex;
                merged.Add(new OcrSemanticUnit($"{curTrim} {next.Text.Trim()}", merged.Count == 0 ? 0 : paraIdx, boxSet.ToArray()));
            }
            else
            {
                if (merged.Count > 0 && cur.ParagraphIndex != prevOrigPara) paraIdx++;
                prevOrigPara = cur.ParagraphIndex;
                merged.Add(cur with { ParagraphIndex = merged.Count == 0 ? 0 : paraIdx });
            }
        }
        return merged;
    }

    private static List<OcrParagraphGroup> MergeStandaloneOrderedMarkerGroups(List<OcrParagraphGroup> groups)
    {
        if (groups.Count < 2) return groups;
        var merged = new List<OcrParagraphGroup>(groups.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            var cur = groups[i];
            string curTrim = cur.Text.Trim();
            if (i + 1 < groups.Count
                && StandaloneOrderedMarkerRegex.IsMatch(curTrim)
                && !OrderedMarkerHeadRegex.IsMatch(groups[i + 1].Text.TrimStart()))
            {
                var next = groups[++i];
                var boxSet = new List<int>(cur.BoxIndices.Length + next.BoxIndices.Length);
                foreach (var idx in cur.BoxIndices) if (!boxSet.Contains(idx)) boxSet.Add(idx);
                foreach (var idx in next.BoxIndices) if (!boxSet.Contains(idx)) boxSet.Add(idx);
                boxSet.Sort();
                merged.Add(new OcrParagraphGroup($"{curTrim} {next.Text.Trim()}", boxSet.ToArray()));
            }
            else
            {
                merged.Add(cur);
            }
        }
        return merged;
    }

    private static string JoinParagraphLinesWithSpans(
        IReadOnlyList<string> rawLines,
        int[] boxIndices,
        out List<(int Start, int End, int BoxIndex)> spans)
    {
        spans = new List<(int, int, int)>(rawLines.Count);
        var acc = new StringBuilder();
        for (int k = 0; k < rawLines.Count; k++)
        {
            string s = rawLines[k]?.Trim() ?? string.Empty;
            if (s.Length == 0) continue;

            int lineStart;
            if (acc.Length == 0)
            {
                lineStart = 0;
                acc.Append(s);
            }
            else if (ClosePunctHeadRegex.IsMatch(s))
            {
                lineStart = acc.Length;
                acc.Append(s);
            }
            else
            {
                char last = acc[^1];
                char first = s[0];
                if (IsCjk(last) && IsCjk(first))
                {
                    lineStart = acc.Length;
                    acc.Append(s);
                }
                else if (HyphenTailRegex.IsMatch(acc.ToString()) && LowerHeadRegex.IsMatch(s))
                {
                    acc.Length -= 1;
                    lineStart = acc.Length;
                    acc.Append(s);
                }
                else if (last == ' ' || IsCjkPunct(last) || IsCjkPunct(first))
                {
                    lineStart = acc.Length;
                    acc.Append(s);
                }
                else
                {
                    acc.Append(' ');
                    lineStart = acc.Length;
                    acc.Append(s);
                }
            }
            spans.Add((lineStart, acc.Length, boxIndices[k]));
        }

        string rawJoined = acc.ToString();
        string spaced = ApplySpacing(rawJoined);
        if (!string.Equals(spaced, rawJoined, StringComparison.Ordinal))
        {
            // ApplySpacing 仅在 CJK 与字母/数字间插入空格，按单调映射更新行区间
            var remapped = new List<(int, int, int)>(spans.Count);
            int rIdx = 0, sIdx = 0;
            int[] map = new int[rawJoined.Length + 1];
            while (rIdx < rawJoined.Length && sIdx < spaced.Length)
            {
                map[rIdx] = sIdx;
                if (rawJoined[rIdx] == spaced[sIdx]) { rIdx++; sIdx++; }
                else if (spaced[sIdx] == ' ') { sIdx++; }
                else { rIdx++; sIdx++; }
            }
            while (rIdx <= rawJoined.Length) { map[rIdx++] = Math.Min(sIdx, spaced.Length); }

            foreach (var sp in spans)
            {
                int ns = map[Math.Clamp(sp.Start, 0, rawJoined.Length)];
                int ne = map[Math.Clamp(sp.End, 0, rawJoined.Length)];
                remapped.Add((ns, Math.Max(ns, ne), sp.BoxIndex));
            }
            spans = remapped;
        }
        return spaced;
    }

    private static List<(int Start, int Length)> SplitParagraphIntoSentenceSpans(string text)
    {
        var result = new List<(int, int)>();
        int start = 0;
        void Add(int end)
        {
            int s = start;
            int e = end;
            while (s < e && char.IsWhiteSpace(text[s])) s++;
            while (e > s && char.IsWhiteSpace(text[e - 1])) e--;
            if (e > s) result.Add((s, e - s));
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
                if (CommonAbbrs.Contains(token + ".")) continue;
                if (i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1])) continue;
                if (token.Length == 1 && char.IsUpper(token[0])) continue;
            }
            int end = i + 1;
            while (end < text.Length && "。！？!?\"'”’」』)）]】".IndexOf(text[end]) >= 0) end++;
            Add(end);
            start = end;
            i = end - 1;
        }
        Add(text.Length);
        return result;
    }

    /// <summary>
    /// 按视觉行距与句末规则将 OCR 物理行框合并为自然段落，并保留每段对应的原始 OCR 框索引。
    /// </summary>
    public static List<OcrParagraphGroup> FormatNaturalParagraphGroups(IReadOnlyList<OcrResultBox>? boxes)
    {
        var result = new List<OcrParagraphGroup>();
        if (boxes == null || boxes.Count == 0) return result;
        var validBoxes = new List<OcrResultBox>(boxes.Count);
        var origIndices = new List<int>(boxes.Count);
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            if (string.IsNullOrWhiteSpace(b.Text)) continue;
            string trimmed = b.Text.Trim();
            if (trimmed.Length == 1 && trimmed[0] < 128 && b.Score < 0.72f) continue;
            validBoxes.Add(b);
            origIndices.Add(b.LineIndex >= 0 ? b.LineIndex : i);
        }
        if (validBoxes.Count == 0) return result;
        if (validBoxes.Count == 1)
        {
            string single = JoinParagraphLines(new[] { validBoxes[0].Text });
            if (!string.IsNullOrWhiteSpace(single))
                result.Add(new OcrParagraphGroup(single, new[] { origIndices[0] }));
            return result;
        }

        float medH = CalculateMedianHeight(validBoxes);
        ReorderTiltedRuns(validBoxes, origIndices, medH);
        float medGap = CalculateMedianGap(validBoxes, medH);
        var paragraphs = GroupBoxesIntoParagraphs(validBoxes, medH, medGap);

        int cursor = 0;
        foreach (var para in paragraphs)
        {
            if (para.Count == 0) continue;
            var boxIndices = new int[para.Count];
            for (int k = 0; k < para.Count; k++)
                boxIndices[k] = origIndices[cursor++];
            string paraText = JoinParagraphLines(para.Select(b => b.Text));
            if (!string.IsNullOrWhiteSpace(paraText))
                result.Add(new OcrParagraphGroup(paraText, boxIndices));
        }
        return MergeStandaloneOrderedMarkerGroups(result);
    }

    private static List<List<OcrResultBox>> GroupBoxesIntoParagraphs(List<OcrResultBox> boxes, float medH, float medGap)
    {
        var paragraphs = new List<List<OcrResultBox>>();
        var currentPara = new List<OcrResultBox> { boxes[0] };
        for (int i = 1; i < boxes.Count; i++)
        {
            var prev = boxes[i - 1];
            var curr = boxes[i];
            if (ShouldBreakParagraph(prev, curr, medH, medGap))
            {
                paragraphs.Add(currentPara);
                currentPara = new List<OcrResultBox> { curr };
            }
            else
            {
                currentPara.Add(curr);
            }
        }
        if (currentPara.Count > 0) paragraphs.Add(currentPara);
        return paragraphs;
    }

    private static bool ShouldBreakParagraph(OcrResultBox prev, OcrResultBox curr, float medH, float medGap)
    {
        string prevText = prev.Text.Trim();
        string currText = curr.Text.Trim();
        if (prevText.Length == 0 || currText.Length == 0) return true;
        if (ClosePunctHeadRegex.IsMatch(currText)) return false;
        if (HasListMarker(currText)) return true;

        float aPrev = OrientedGeometry.EstimateRawAngleDeg(prev.Polygon, false);
        float aCurr = OrientedGeometry.EstimateRawAngleDeg(curr.Polygon, false);
        if (MathF.Abs(aPrev - aCurr) > 6f) return true;

        float avgAng = (aPrev + aCurr) * 0.5f;
        float gapY, prevLeft, prevRight, currLeft, currRight, prevW, currW;
        if (MathF.Abs(avgAng) >= OrientedGeometry.MinTiltAngleDeg)
        {
            float ox = prev.Bounds.Left + prev.Bounds.Width * 0.5f;
            float oy = prev.Bounds.Top + prev.Bounds.Height * 0.5f;
            var pL = OrientedGeometry.ProjectToLocal(prev.Polygon, prev.Bounds, ox, oy, avgAng);
            var cL = OrientedGeometry.ProjectToLocal(curr.Polygon, curr.Bounds, ox, oy, avgAng);
            gapY = cL.MinV - pL.MaxV;
            prevLeft = pL.MinU; prevRight = pL.MaxU; prevW = pL.Width;
            currLeft = cL.MinU; currRight = cL.MaxU; currW = cL.Width;
        }
        else
        {
            gapY = curr.Bounds.Top - prev.Bounds.Bottom;
            prevLeft = prev.Bounds.Left; prevRight = prev.Bounds.Right; prevW = prev.Bounds.Width;
            currLeft = curr.Bounds.Left; currRight = curr.Bounds.Right; currW = curr.Bounds.Width;
        }

        float maxAllowedGap = Math.Max(medH * 1.35f, Math.Max(medGap * 2.2f, 18f));
        if (gapY > maxAllowedGap) return true;

        float overlapX = Math.Max(0f, Math.Min(prevRight, currRight) - Math.Max(prevLeft, currLeft));
        float minW = Math.Min(prevW, currW);
        if (minW > 20f && overlapX / minW < 0.12f && gapY < medH * 0.5f) return true;

        if (IsLikelyHeading(prev, curr, prevText, currText, medH)) return true;
        if (IsSentenceEnd(prevText))
        {
            if (gapY > Math.Max(medGap * 1.15f, 6f) || currLeft > prevLeft + medH * 0.8f) return true;
            char nextFirst = currText[0];
            if (IsCjk(nextFirst) || char.IsUpper(nextFirst)) return true;
        }
        return false;
    }

    public static bool HasListMarker(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return BulletMarkerHeadRegex.IsMatch(text) || OrderedMarkerHeadRegex.IsMatch(text);
    }

    private static bool IsSentenceEnd(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        char last = text[^1];
        if (last == '。' || last == '！' || last == '？' || last == '…') return true;
        if ((last == '”' || last == '’' || last == '」' || last == '』' || last == '）' || last == ')' || last == '"') && text.Length >= 2)
        {
            char prevChar = text[^2];
            if (prevChar == '。' || prevChar == '！' || prevChar == '？' || prevChar == '…' || prevChar == '.' || prevChar == '!' || prevChar == '?') return true;
        }
        if (last == '!' || last == '?') return true;
        if (last == '.')
        {
            if (text.Length >= 2 && char.IsDigit(text[^2])) return false;
            int spaceIdx = text.LastIndexOf(' ');
            string lastWord = spaceIdx >= 0 ? text[(spaceIdx + 1)..] : text;
            if (CommonAbbrs.Contains(lastWord)) return false;
            if (lastWord.StartsWith("http", StringComparison.OrdinalIgnoreCase) || lastWord.Contains("/") || lastWord.Contains((char)92)) return false;
            return true;
        }
        return false;
    }

    private static bool IsLikelyHeading(OcrResultBox prev, OcrResultBox curr, string prevText, string currText, float medH)
    {
        if (prevText.Length > 16) return false;
        char last = prevText[^1];
        if (last == '，' || last == '、' || last == ',' || last == '-' || last == '—' || last == '：' || last == ':') return false;
        float prevH = OrientedGeometry.MeasurePolygonSize(prev.Polygon, prev.Bounds, isVertical: false).Height;
        if (prevH >= medH * 1.22f) return true;
        bool hasPunct = prevText.Any(c => char.IsPunctuation(c) || char.IsSymbol(c));
        if (!hasPunct && prevText.Length <= 10 && currText.Length >= 15) return true;
        return false;
    }

    public static string JoinParagraphLines(IEnumerable<string> lines)
    {
        if (lines == null) return string.Empty;
        var list = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
        if (list.Count == 0) return string.Empty;
        if (list.Count == 1) return ApplySpacing(list[0]);

        var acc = new StringBuilder(list[0]);
        for (int k = 1; k < list.Count; k++)
        {
            string s = list[k];
            if (s.Length == 0) continue;
            if (ClosePunctHeadRegex.IsMatch(s)) { acc.Append(s); continue; }

            char last = acc.Length > 0 ? acc[^1] : (char)0;
            char first = s[0];
            if (last != (char)0 && IsCjk(last) && IsCjk(first)) acc.Append(s);
            else if (last != (char)0 && HyphenTailRegex.IsMatch(acc.ToString()) && LowerHeadRegex.IsMatch(s)) { acc.Length -= 1; acc.Append(s); }
            else if (last == ' ') acc.Append(s);
            else if (last != (char)0 && (IsCjkPunct(last) || IsCjkPunct(first))) acc.Append(s);
            else acc.Append(' ').Append(s);
        }
        return ApplySpacing(acc.ToString());
    }

    private static bool IsCjk(char c) =>
        (c >= '一' && c <= '鿿') ||
        (c >= '㐀' && c <= '䶿') ||
        (c >= '　' && c <= '〿') ||
        (c >= '＀' && c <= '￯') ||
        c == '—' || c == '…' || c == '《' || c == '》' ||
        c == '“' || c == '”' || c == '‘' || c == '’';

    private static bool IsCjkPunct(char c) =>
        c == '，' || c == '。' || c == '！' || c == '？' || c == '；' || c == '：' ||
        c == '、' || c == '（' || c == '）' || c == '《' || c == '》' || c == '【' ||
        c == '】' || c == '“' || c == '”' || c == '‘' || c == '’' || c == '「' ||
        c == '」' || c == '『' || c == '』' || c == '—' || c == '…';

    private static string ApplySpacing(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // 只在两侧字符之间插入空格，不能把整个匹配（含识别出的两个字符）替换掉。
        return CjkToAlnumRegex.Replace(AlnumToCjkRegex.Replace(text, "$1 $2"), "$1 $2");
    }

    private static float CalculateMedianHeight(List<OcrResultBox> boxes)
    {
        var heights = boxes
            .Select(b => OrientedGeometry.MeasurePolygonSize(b.Polygon, b.Bounds, isVertical: false).Height)
            .Where(h => h > 2f)
            .OrderBy(h => h)
            .ToList();
        if (heights.Count == 0) return 20f;
        return heights[heights.Count / 2];
    }

    private static void ReorderTiltedRuns(List<OcrResultBox> boxes, List<int> origIndices, float medH)
    {
        int i = 0;
        float rowBucket = Math.Max(8f, medH * 0.65f);
        while (i < boxes.Count)
        {
            float baseAng = OrientedGeometry.EstimateRawAngleDeg(boxes[i].Polygon, false);
            if (MathF.Abs(baseAng) < OrientedGeometry.MinTiltAngleDeg) { i++; continue; }

            int j = i + 1;
            while (j < boxes.Count)
            {
                float a = OrientedGeometry.EstimateRawAngleDeg(boxes[j].Polygon, false);
                if (MathF.Abs(a - baseAng) > 6f) break;
                j++;
            }

            if (j - i >= 2)
            {
                double wSum = 0, angSum = 0;
                for (int k = i; k < j; k++)
                {
                    float w = Math.Max(1f, OrientedGeometry.MeasurePolygonSize(boxes[k].Polygon, boxes[k].Bounds, false).Width);
                    wSum += w;
                    angSum += OrientedGeometry.EstimateRawAngleDeg(boxes[k].Polygon, false) * w;
                }
                float avgAng = (float)(angSum / Math.Max(1.0, wSum));
                float ox = boxes[i].Bounds.Left + boxes[i].Bounds.Width * 0.5f;
                float oy = boxes[i].Bounds.Top + boxes[i].Bounds.Height * 0.5f;

                var items = new List<(OcrResultBox Box, int OrigIdx, float CenterV, float MinU)>(j - i);
                for (int k = i; k < j; k++)
                {
                    var span = OrientedGeometry.ProjectToLocal(boxes[k].Polygon, boxes[k].Bounds, ox, oy, avgAng);
                    items.Add((boxes[k], origIndices[k], span.CenterV, span.MinU));
                }
                // 按旋转局部行带（允许同行被荧光笔/标点拆开的左右半段按 U 排序）重排阅读顺序
                items.Sort((a, b) =>
                {
                    if (MathF.Abs(a.CenterV - b.CenterV) <= rowBucket)
                        return a.MinU.CompareTo(b.MinU);
                    return a.CenterV.CompareTo(b.CenterV);
                });
                for (int k = 0; k < items.Count; k++)
                {
                    boxes[i + k] = items[k].Box;
                    origIndices[i + k] = items[k].OrigIdx;
                }
            }
            i = j;
        }
    }

    private static float CalculateMedianGap(List<OcrResultBox> boxes, float medH)
    {
        var gaps = new List<float>();
        float cap = Math.Max(24f, medH * 1.2f);
        for (int i = 1; i < boxes.Count; i++)
        {
            var prev = boxes[i - 1];
            var curr = boxes[i];
            float aPrev = OrientedGeometry.EstimateRawAngleDeg(prev.Polygon, false);
            float aCurr = OrientedGeometry.EstimateRawAngleDeg(curr.Polygon, false);
            if (MathF.Abs(aPrev - aCurr) > 6f) continue;

            float avgAng = (aPrev + aCurr) * 0.5f;
            float diff;
            if (MathF.Abs(avgAng) >= OrientedGeometry.MinTiltAngleDeg)
            {
                float ox = prev.Bounds.Left + prev.Bounds.Width * 0.5f;
                float oy = prev.Bounds.Top + prev.Bounds.Height * 0.5f;
                var pL = OrientedGeometry.ProjectToLocal(prev.Polygon, prev.Bounds, ox, oy, avgAng);
                var cL = OrientedGeometry.ProjectToLocal(curr.Polygon, curr.Bounds, ox, oy, avgAng);
                diff = cL.MinV - pL.MaxV;
            }
            else
            {
                diff = curr.Bounds.Top - prev.Bounds.Bottom;
            }
            if (diff >= 0f && diff <= cap) gaps.Add(diff);
        }
        if (gaps.Count == 0) return 6f;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }
}
