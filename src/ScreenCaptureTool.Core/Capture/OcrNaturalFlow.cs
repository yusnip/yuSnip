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
    private static readonly Regex TrailingMisreadQuoteRegex = new(@"([.!?])\s+(?:9|99)$", RegexOptions.Compiled);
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
        var paragraphs = GroupBoxesIntoParagraphs(validBoxes, origIndices, medH, medGap);

        int paraIdx = 0;
        foreach (var para in paragraphs)
        {
            if (para.Count == 0) continue;
            var paraBoxIndices = new int[para.Count];
            var paraTexts = new List<string>(para.Count);
            for (int k = 0; k < para.Count; k++)
            {
                paraBoxIndices[k] = para[k].OrigIdx;
                paraTexts.Add(para[k].Box.Text);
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
        string normalized = NormalizeMisreadClosingQuote(spaced);
        if (!string.Equals(normalized, spaced, StringComparison.Ordinal))
        {
            int maxLen = normalized.Length;
            for (int k = 0; k < spans.Count; k++)
            {
                var sp = spans[k];
                int ns = Math.Min(sp.Start, maxLen);
                int ne = Math.Min(sp.End, maxLen);
                spans[k] = (ns, Math.Max(ns, ne), sp.BoxIndex);
            }
            return normalized;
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
                int nextIdx = i + 1;
                while (nextIdx < text.Length && (text[nextIdx] == ' ' || text[nextIdx] == '\t')) nextIdx++;
                if (nextIdx < text.Length && char.IsLower(text[nextIdx])) continue;
            }
            int end = i + 1;
            while (end < text.Length && "。！？!?\"'”’」』)）]】".IndexOf(text[end]) >= 0) end++;
            // 若句末之后仅剩 1~2 个不含字母的残余字符（如引号被误识为 "9" / "99"），并入当前句，不单拆空壳对照项
            string tail = text.Substring(end).Trim();
            if (tail.Length > 0 && tail.Length <= 2 && !tail.Any(char.IsLetter))
                end = text.Length;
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
        var paragraphs = GroupBoxesIntoParagraphs(validBoxes, origIndices, medH, medGap);

        foreach (var para in paragraphs)
        {
            if (para.Count == 0) continue;
            var boxIndices = new int[para.Count];
            for (int k = 0; k < para.Count; k++)
                boxIndices[k] = para[k].OrigIdx;
            string paraText = JoinParagraphLines(para.Select(b => b.Box.Text));
            if (!string.IsNullOrWhiteSpace(paraText))
                result.Add(new OcrParagraphGroup(paraText, boxIndices));
        }
        return MergeStandaloneOrderedMarkerGroups(result);
    }

    private static List<List<(OcrResultBox Box, int OrigIdx)>> GroupBoxesIntoParagraphs(
        List<OcrResultBox> boxes,
        List<int> origIndices,
        float medH,
        float medGap)
    {
        int n = boxes.Count;
        var heights = new float[n];
        var angles = new float[n];
        for (int i = 0; i < n; i++)
        {
            float h = OrientedGeometry.MeasurePolygonSize(boxes[i].Polygon, boxes[i].Bounds, isVertical: false).Height;
            heights[i] = h > 1f ? h : MathF.Max(1f, boxes[i].Bounds.Height);
            angles[i] = OrientedGeometry.EstimateRawAngleDeg(boxes[i].Polygon, false);
        }

        var bestPrev = new int[n];
        var bestGap = new float[n];
        var bestOverlapRatio = new float[n];
        Array.Fill(bestPrev, -1);

        static void ProjectPair(
            OcrResultBox a, OcrResultBox b, float avgAng,
            out float aLeft, out float aRight, out float aW, out float aCy,
            out float bLeft, out float bRight, out float bW, out float bCy,
            out float gapY, out bool useLocal, out float ox, out float oy)
        {
            if (MathF.Abs(avgAng) >= OrientedGeometry.MinTiltAngleDeg)
            {
                useLocal = true;
                ox = a.Bounds.Left + a.Bounds.Width * 0.5f;
                oy = a.Bounds.Top + a.Bounds.Height * 0.5f;
                var pL = OrientedGeometry.ProjectToLocal(a.Polygon, a.Bounds, ox, oy, avgAng);
                var cL = OrientedGeometry.ProjectToLocal(b.Polygon, b.Bounds, ox, oy, avgAng);
                aLeft = pL.MinU; aRight = pL.MaxU; aW = pL.Width; aCy = pL.CenterV;
                bLeft = cL.MinU; bRight = cL.MaxU; bW = cL.Width; bCy = cL.CenterV;
                gapY = cL.MinV - pL.MaxV;
            }
            else
            {
                useLocal = false;
                ox = 0f; oy = 0f;
                aLeft = a.Bounds.Left; aRight = a.Bounds.Right; aW = a.Bounds.Width; aCy = (a.Bounds.Top + a.Bounds.Bottom) * 0.5f;
                bLeft = b.Bounds.Left; bRight = b.Bounds.Right; bW = b.Bounds.Width; bCy = (b.Bounds.Top + b.Bounds.Bottom) * 0.5f;
                gapY = b.Bounds.Top - a.Bounds.Bottom;
            }
        }

        for (int j = 0; j < n; j++)
        {
            int chosen = -1;
            float chosenGap = float.MaxValue;
            float chosenRatio = -1f;

            for (int i = 0; i < n; i++)
            {
                if (i == j) continue;
                if (MathF.Abs(angles[i] - angles[j]) > 6f) continue;

                float avgAng = (angles[i] + angles[j]) * 0.5f;
                ProjectPair(boxes[i], boxes[j], avgAng,
                    out float prevLeft, out float prevRight, out float prevW, out float prevCy,
                    out float currLeft, out float currRight, out float currW, out float currCy,
                    out float gapY, out bool useLocal, out float ox, out float oy);

                if (prevCy >= currCy) continue;
                float minH = MathF.Min(heights[i], heights[j]);
                float maxH = MathF.Max(heights[i], heights[j]);
                if (gapY < -minH * 0.45f) continue;

                // 相邻两行字号/行高比硬断段，防止 Logo 小字与大标题/正文粘连
                if (minH > 4f && maxH / minH >= 1.42f) continue;

                float pairH = (heights[i] + heights[j]) * 0.5f;
                float localGapCap = MathF.Max(pairH * 1.35f, 14f);
                float maxAllowedGap = pairH >= medH * 0.8f
                    ? MathF.Max(localGapCap, MathF.Max(medGap * 2.2f, 18f))
                    : localGapCap;
                if (gapY > maxAllowedGap) continue;

                float overlapX = MathF.Max(0f, MathF.Min(prevRight, currRight) - MathF.Max(prevLeft, currLeft));
                float minW = MathF.Min(prevW, currW);
                float overlapRatio = overlapX / MathF.Max(1f, minW);
                if (overlapX <= 0f || (minW > 20f && overlapRatio < 0.22f)) continue;

                // 防止同行右半栏小框越过左侧主框错误连上下方整行（如 Shingo Tsuji 连上 小林秀幸 Hideyuki Kobayashi）
                bool hasLeftBandSibling = false;
                for (int m = 0; m < n; m++)
                {
                    if (m == i || m == j) continue;
                    float mLeft, mRight, mTop, mBot;
                    if (useLocal)
                    {
                        var mL = OrientedGeometry.ProjectToLocal(boxes[m].Polygon, boxes[m].Bounds, ox, oy, avgAng);
                        mLeft = mL.MinU; mRight = mL.MaxU; mTop = mL.MinV; mBot = mL.MaxV;
                    }
                    else
                    {
                        mLeft = boxes[m].Bounds.Left; mRight = boxes[m].Bounds.Right;
                        mTop = boxes[m].Bounds.Top; mBot = boxes[m].Bounds.Bottom;
                    }
                    float iTop = useLocal
                        ? OrientedGeometry.ProjectToLocal(boxes[i].Polygon, boxes[i].Bounds, ox, oy, avgAng).MinV
                        : boxes[i].Bounds.Top;
                    float iBot = useLocal
                        ? OrientedGeometry.ProjectToLocal(boxes[i].Polygon, boxes[i].Bounds, ox, oy, avgAng).MaxV
                        : boxes[i].Bounds.Bottom;
                    float bandOverlap = MathF.Min(mBot, iBot) - MathF.Max(mTop, iTop);
                    float minBandH = MathF.Min(heights[m], heights[i]);
                    if (bandOverlap >= 0.45f * MathF.Max(1f, minBandH)
                        && mRight <= prevLeft + pairH
                        && MathF.Min(mRight, currRight) > MathF.Max(mLeft, currLeft)
                        && MathF.Abs(currLeft - mLeft) < MathF.Abs(currLeft - prevLeft) - pairH * 0.5f)
                    {
                        hasLeftBandSibling = true;
                        break;
                    }
                }
                if (hasLeftBandSibling) continue;

                // 排除中间被其他行遮挡/夹断的跨行配对
                bool blocked = false;
                for (int k = 0; k < n; k++)
                {
                    if (k == i || k == j) continue;
                    float kLeft, kRight, kCy;
                    if (useLocal)
                    {
                        var kL = OrientedGeometry.ProjectToLocal(boxes[k].Polygon, boxes[k].Bounds, ox, oy, avgAng);
                        kLeft = kL.MinU; kRight = kL.MaxU; kCy = kL.CenterV;
                    }
                    else
                    {
                        kLeft = boxes[k].Bounds.Left; kRight = boxes[k].Bounds.Right;
                        kCy = (boxes[k].Bounds.Top + boxes[k].Bounds.Bottom) * 0.5f;
                    }
                    if (kCy <= prevCy || kCy >= currCy) continue;
                    bool hitPrev = MathF.Min(prevRight, kRight) > MathF.Max(prevLeft, kLeft);
                    bool hitCurr = MathF.Min(currRight, kRight) > MathF.Max(currLeft, kLeft);
                    if (hitPrev && hitCurr) { blocked = true; break; }
                }
                if (blocked) continue;

                float effGap = MathF.Max(0f, gapY);
                if (chosen < 0
                    || effGap < chosenGap - 0.5f
                    || (MathF.Abs(effGap - chosenGap) <= 0.5f && overlapRatio > chosenRatio))
                {
                    chosen = i;
                    chosenGap = effGap;
                    chosenRatio = overlapRatio;
                }
            }

            if (chosen >= 0)
            {
                bestPrev[j] = chosen;
                bestGap[j] = chosenGap;
                bestOverlapRatio[j] = chosenRatio;
            }
        }

        // 扇出保护：若同一行向下指向多个水平互不重叠的子列（横幅标题），断开全部向下边；否则仅保留最近子行
        var childrenMap = new Dictionary<int, List<int>>();
        for (int j = 0; j < n; j++)
        {
            int p = bestPrev[j];
            if (p < 0) continue;
            if (!childrenMap.TryGetValue(p, out var list))
            {
                list = new List<int>();
                childrenMap[p] = list;
            }
            list.Add(j);
        }
        foreach (var kv in childrenMap)
        {
            var kids = kv.Value;
            if (kids.Count < 2) continue;

            float refAng = angles[kv.Key];
            bool useLocal = MathF.Abs(refAng) >= OrientedGeometry.MinTiltAngleDeg;
            float ox = boxes[kv.Key].Bounds.Left + boxes[kv.Key].Bounds.Width * 0.5f;
            float oy = boxes[kv.Key].Bounds.Top + boxes[kv.Key].Bounds.Height * 0.5f;

            bool hasDisjointPair = false;
            for (int a = 0; a < kids.Count && !hasDisjointPair; a++)
            {
                float lA, rA;
                if (useLocal)
                {
                    var sA = OrientedGeometry.ProjectToLocal(boxes[kids[a]].Polygon, boxes[kids[a]].Bounds, ox, oy, refAng);
                    lA = sA.MinU; rA = sA.MaxU;
                }
                else
                {
                    lA = boxes[kids[a]].Bounds.Left; rA = boxes[kids[a]].Bounds.Right;
                }
                for (int b = a + 1; b < kids.Count; b++)
                {
                    float lB, rB;
                    if (useLocal)
                    {
                        var sB = OrientedGeometry.ProjectToLocal(boxes[kids[b]].Polygon, boxes[kids[b]].Bounds, ox, oy, refAng);
                        lB = sB.MinU; rB = sB.MaxU;
                    }
                    else
                    {
                        lB = boxes[kids[b]].Bounds.Left; rB = boxes[kids[b]].Bounds.Right;
                    }
                    if (MathF.Min(rA, rB) <= MathF.Max(lA, lB))
                    {
                        hasDisjointPair = true;
                        break;
                    }
                }
            }

            if (hasDisjointPair)
            {
                foreach (int c in kids) bestPrev[c] = -1;
            }
            else
            {
                int keep = kids[0];
                for (int a = 1; a < kids.Count; a++)
                {
                    int c = kids[a];
                    if (bestGap[c] < bestGap[keep] - 0.5f
                        || (MathF.Abs(bestGap[c] - bestGap[keep]) <= 0.5f && bestOverlapRatio[c] > bestOverlapRatio[keep]))
                    {
                        keep = c;
                    }
                }
                foreach (int c in kids)
                {
                    if (c != keep) bestPrev[c] = -1;
                }
            }
        }

        // 在保留的几何链边上做语义断段检查
        for (int j = 0; j < n; j++)
        {
            int i = bestPrev[j];
            if (i < 0) continue;
            if (ShouldBreakParagraph(boxes[i], boxes[j], heights[i], heights[j], angles[i], angles[j], medH, medGap))
                bestPrev[j] = -1;
        }

        var next = new int[n];
        Array.Fill(next, -1);
        for (int j = 0; j < n; j++)
        {
            int i = bestPrev[j];
            if (i >= 0) next[i] = j;
        }

        var visited = new bool[n];
        var rawParagraphs = new List<(List<(OcrResultBox Box, int OrigIdx)> Items, float MinTop, float MaxBottom, float MinLeft, float Height)>();
        void CollectChain(int head)
        {
            var items = new List<(OcrResultBox Box, int OrigIdx)>();
            float minTop = float.MaxValue, maxBottom = float.MinValue, minLeft = float.MaxValue;
            int cur = head;
            while (cur >= 0 && !visited[cur])
            {
                visited[cur] = true;
                var box = boxes[cur];
                items.Add((box, origIndices[cur]));
                minTop = MathF.Min(minTop, box.Bounds.Top);
                maxBottom = MathF.Max(maxBottom, box.Bounds.Bottom);
                minLeft = MathF.Min(minLeft, box.Bounds.Left);
                cur = next[cur];
            }
            if (items.Count > 0)
                rawParagraphs.Add((items, minTop, maxBottom, minLeft, MathF.Max(1f, maxBottom - minTop)));
        }

        for (int i = 0; i < n; i++)
        {
            if (bestPrev[i] < 0 && !visited[i])
                CollectChain(i);
        }
        for (int i = 0; i < n; i++)
        {
            if (!visited[i])
                CollectChain(i);
        }

        // 按水平视觉行带排序：同行多卡片（如底部 4 枚徽章）严格按从左到右排列
        rawParagraphs.Sort((a, b) =>
        {
            int cmp = a.MinTop.CompareTo(b.MinTop);
            return cmp != 0 ? cmp : a.MinLeft.CompareTo(b.MinLeft);
        });

        var bands = new List<(float BandTop, float BandBottom, float RepHeight, List<(List<(OcrResultBox Box, int OrigIdx)> Items, float MinTop, float MaxBottom, float MinLeft, float Height)> Paras)>();
        foreach (var p in rawParagraphs)
        {
            bool placed = false;
            for (int b = 0; b < bands.Count; b++)
            {
                var band = bands[b];
                float ov = MathF.Min(p.MaxBottom, band.BandBottom) - MathF.Max(p.MinTop, band.BandTop);
                float minBandH = MathF.Min(p.Height, band.RepHeight);
                if (ov > 0f && ov >= 0.35f * MathF.Max(1f, minBandH))
                {
                    band.Paras.Add(p);
                    bands[b] = (MathF.Min(band.BandTop, p.MinTop), MathF.Max(band.BandBottom, p.MaxBottom), band.RepHeight, band.Paras);
                    placed = true;
                    break;
                }
            }
            if (!placed)
            {
                bands.Add((p.MinTop, p.MaxBottom, p.Height, new() { p }));
            }
        }

        bands.Sort((a, b) => a.BandTop.CompareTo(b.BandTop));
        var result = new List<List<(OcrResultBox Box, int OrigIdx)>>(rawParagraphs.Count);
        foreach (var band in bands)
        {
            band.Paras.Sort((a, b) => a.MinLeft.CompareTo(b.MinLeft));
            foreach (var p in band.Paras)
                result.Add(p.Items);
        }
        return result;
    }

    private static bool ShouldBreakParagraph(
        OcrResultBox prev, OcrResultBox curr,
        float prevH, float currH,
        float aPrev, float aCurr,
        float medH, float medGap)
    {
        string prevText = prev.Text.Trim();
        string currText = curr.Text.Trim();
        if (prevText.Length == 0 || currText.Length == 0) return true;
        if (ClosePunctHeadRegex.IsMatch(currText)) return false;
        if (HasListMarker(currText)) return true;
        if (TranslationTextFilter.IsNonTranslatablePassthrough(prevText) != TranslationTextFilter.IsNonTranslatablePassthrough(currText)) return true;
        if (curr.CharX is { Length: >= 2 } && (curr.CharX[0] - curr.Bounds.Left) >= MathF.Max(10f, currH * 0.55f)) return true;

        float avgAng = (aPrev + aCurr) * 0.5f;
        float gapY, prevLeft, currLeft;
        if (MathF.Abs(avgAng) >= OrientedGeometry.MinTiltAngleDeg)
        {
            float ox = prev.Bounds.Left + prev.Bounds.Width * 0.5f;
            float oy = prev.Bounds.Top + prev.Bounds.Height * 0.5f;
            var pL = OrientedGeometry.ProjectToLocal(prev.Polygon, prev.Bounds, ox, oy, avgAng);
            var cL = OrientedGeometry.ProjectToLocal(curr.Polygon, curr.Bounds, ox, oy, avgAng);
            gapY = cL.MinV - pL.MaxV;
            prevLeft = pL.MinU;
            currLeft = cL.MinU;
        }
        else
        {
            gapY = curr.Bounds.Top - prev.Bounds.Bottom;
            prevLeft = prev.Bounds.Left;
            currLeft = curr.Bounds.Left;
        }

        float pairH = (prevH + currH) * 0.5f;
        if (IsLikelyHeading(prevText, currText, prevH, currH, gapY)) return true;

        // 独立姓名/短条目列表断段（如 "小林秀幸 Hideyuki Kobayashi" 与 "鈴木庸氏 Youji Suzuki"）
        if (gapY >= pairH * 0.45f && prevText.Length <= 36 && currText.Length <= 36
            && IsCjk(prevText[0]) && IsCjk(currText[0])
            && HasTrailingLatinWord(prevText) && HasTrailingLatinWord(currText))
            return true;

        if (IsSentenceEnd(prevText))
        {
            // 若句号后紧跟小写字母开头行，多为 OCR 将逗号误识为句号（如 "brilliance. and special"），不强行断段
            if (prevText[^1] == '.' && char.IsLower(currText[0])) return false;
            if (gapY > MathF.Max(medGap * 1.15f, 6f) || currLeft > prevLeft + pairH * 0.8f) return true;
            char nextFirst = currText[0];
            if (IsCjk(nextFirst) || char.IsUpper(nextFirst)) return true;
        }
        return false;
    }

    private static bool HasTrailingLatinWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int end = text.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(text[end])) end--;
        int latinCount = 0;
        for (int i = end; i >= 0; i--)
        {
            char c = text[i];
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latinCount++;
            else if (c is '.' or '-' or '\'') continue;
            else break;
        }
        return latinCount >= 2;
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

    private static bool IsLikelyHeading(string prevText, string currText, float prevH, float currH, float gapY)
    {
        if (prevText.Length > 16) return false;
        char last = prevText[^1];
        if (last == '，' || last == '、' || last == ',' || last == '-' || last == '—' || last == '：' || last == ':') return false;
        if (currText.Length > 0 && char.IsLower(currText[0])) return false;
        if (gapY >= 0f && currH > 4f && prevH >= currH * 1.28f) return true;
        bool hasPunct = prevText.Any(c => char.IsPunctuation(c) || char.IsSymbol(c));
        if (!hasPunct && prevText.Length <= 10 && currText.Length >= 15) return true;
        return false;
    }

    /// <summary>
    /// 仅在存在未闭合前双引号（“ 或奇数个 "）且句末标点后紧跟 "9"/"99" 时，将手绘右引号误识还原为闭合引号。
    /// </summary>
    public static string NormalizeMisreadClosingQuote(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 4) return text;
        string trimmed = text.TrimEnd();
        if (!TrailingMisreadQuoteRegex.IsMatch(trimmed)) return text;

        int openCurly = trimmed.LastIndexOf('“');
        bool unclosedCurly = openCurly >= 0 && trimmed.IndexOf('”', openCurly + 1) < 0;
        bool unclosedAscii = !unclosedCurly && trimmed.TrimStart().StartsWith('"') && trimmed.Count(c => c == '"') % 2 == 1;
        if (!unclosedCurly && !unclosedAscii) return text;

        string closeQuote = unclosedCurly ? "”" : "\"";
        return TrailingMisreadQuoteRegex.Replace(trimmed, "$1" + closeQuote);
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
        return NormalizeMisreadClosingQuote(ApplySpacing(acc.ToString()));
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
