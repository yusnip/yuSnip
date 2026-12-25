using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using ScreenCaptureTool.Core.Capture.Annotations;

namespace ScreenCaptureTool.Core.Capture;

/// <summary>
/// 统一的 OCR 文字行带与选字布局引擎（截图与贴图共用）。
/// 复用 StickerWindow 经实战验证的行带切分规则：
/// - 竖向只在横向有重叠的邻行之间按中点切带，防大小标题互裁；
/// - 横向严格零容差，防行末空白与两栏缝隙误选；
/// - 按横排上缘 + 排内左缘排出阅读顺序号，支持跨行连续拖选。
/// </summary>
public sealed class OcrTextBandLayout
{
    private readonly List<OcrWordRegion> _words;
    private readonly List<WordLineBand> _bands;
    private readonly Dictionary<int, LineMeta> _lineMetas;
    private readonly int[] _wordReadingSeq;
    private readonly int[] _seqToWordIndex;
    private readonly Dictionary<int, int> _lineIdToBandIndex;

    private struct WordLineBand
    {
        public int LineIndex;
        public float RealLeft, RealTop, RealRight, RealBottom;
        public float BandTop, BandBottom;
        public List<int> Indices;
    }

    private readonly struct LineMeta
    {
        public readonly PointF[]? Polygon;
        public readonly float SkewAngleDeg;

        public LineMeta(PointF[]? polygon, float skewAngleDeg)
        {
            Polygon = polygon;
            SkewAngleDeg = skewAngleDeg;
        }
    }

    private OcrTextBandLayout(
        List<OcrWordRegion> words,
        List<WordLineBand> bands,
        Dictionary<int, LineMeta> lineMetas,
        int[] wordReadingSeq,
        int[] seqToWordIndex,
        Dictionary<int, int> lineIdToBandIndex)
    {
        _words = words;
        _bands = bands;
        _lineMetas = lineMetas;
        _wordReadingSeq = wordReadingSeq;
        _seqToWordIndex = seqToWordIndex;
        _lineIdToBandIndex = lineIdToBandIndex;
    }

    public IReadOnlyList<OcrWordRegion> Words => _words;

    public bool IsEmpty => _words.Count == 0;

    /// <summary>由行级 OCR 结果一次构建逐字框与行带布局。</summary>
    public static OcrTextBandLayout Build(IReadOnlyList<OcrLineRegion>? lines)
    {
        if (lines == null || lines.Count == 0)
        {
            return new OcrTextBandLayout(
                new List<OcrWordRegion>(),
                new List<WordLineBand>(),
                new Dictionary<int, LineMeta>(),
                Array.Empty<int>(),
                Array.Empty<int>(),
                new Dictionary<int, int>());
        }

        var words = PaddleOcrService.BuildWordRegionsFromLines(lines);
        var lineMetas = new Dictionary<int, LineMeta>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            OcrLineRegion line = lines[i];
            if (line == null) continue;
            float skew = ComputeSkewAngleDeg(line.Polygon);
            PointF[]? polyCopy = line.Polygon is { Length: >= 4 } p && MathF.Abs(skew) > 3.0f
                ? (PointF[])p.Clone()
                : null;
            lineMetas[line.LineIndex] = new LineMeta(polyCopy, skew);
        }

        return BuildCore(words, lineMetas);
    }

    /// <summary>由已有的逐字框构建行带布局（不含倾斜多边形信息时回退水平框）。</summary>
    public static OcrTextBandLayout Build(IReadOnlyList<OcrWordRegion>? words)
    {
        var copy = words != null ? new List<OcrWordRegion>(words) : new List<OcrWordRegion>();
        return BuildCore(copy, new Dictionary<int, LineMeta>());
    }

    private static OcrTextBandLayout BuildCore(List<OcrWordRegion> words, Dictionary<int, LineMeta> lineMetas)
    {
        var bands = new List<WordLineBand>();
        var lineIdToBandIndex = new Dictionary<int, int>();

        if (words.Count == 0)
        {
            return new OcrTextBandLayout(words, bands, lineMetas, Array.Empty<int>(), Array.Empty<int>(), lineIdToBandIndex);
        }

        int[] wordReadingSeq = new int[words.Count];
        Array.Fill(wordReadingSeq, -1);
        int[] seqToWordIndex = new int[words.Count];
        Array.Fill(seqToWordIndex, -1);

        var byLine = new Dictionary<int, List<int>>();
        for (int i = 0; i < words.Count; i++)
        {
            int lineIdx = words[i].LineIndex;
            if (!byLine.TryGetValue(lineIdx, out var lst))
            {
                lst = new List<int>();
                byLine[lineIdx] = lst;
            }
            lst.Add(i);
        }

        foreach (var kv in byLine)
        {
            var indices = kv.Value;
            indices.Sort((a, b) => words[a].Bounds.Left.CompareTo(words[b].Bounds.Left));

            float minL = float.MaxValue, minT = float.MaxValue;
            float maxR = float.MinValue, maxB = float.MinValue;
            foreach (int idx in indices)
            {
                RectangleF b = words[idx].Bounds;
                if (b.Left < minL) minL = b.Left;
                if (b.Top < minT) minT = b.Top;
                if (b.Right > maxR) maxR = b.Right;
                if (b.Bottom > maxB) maxB = b.Bottom;
            }

            lineIdToBandIndex[kv.Key] = bands.Count;
            bands.Add(new WordLineBand
            {
                LineIndex = kv.Key,
                Indices = indices,
                RealLeft = minL,
                RealTop = minT,
                RealRight = maxR,
                RealBottom = maxB,
                BandTop = float.MinValue,
                BandBottom = float.MaxValue,
            });
        }

        // ① 竖向按横向重叠邻行中点切带
        for (int i = 0; i < bands.Count; i++)
        {
            var self = bands[i];
            float aboveBottom = float.MinValue;
            float belowTop = float.MaxValue;
            for (int j = 0; j < bands.Count; j++)
            {
                if (j == i) continue;
                var other = bands[j];
                if (!BandsOverlapX(in self, in other)) continue;
                if (other.RealBottom <= self.RealTop && other.RealBottom > aboveBottom) aboveBottom = other.RealBottom;
                if (other.RealTop >= self.RealBottom && other.RealTop < belowTop) belowTop = other.RealTop;
            }
            if (aboveBottom > float.MinValue) self.BandTop = self.RealTop - (self.RealTop - aboveBottom) * 0.5f;
            if (belowTop < float.MaxValue) self.BandBottom = self.RealBottom + (belowTop - self.RealBottom) * 0.5f;
            bands[i] = self;
        }

        // ② 排出阅读顺序号（竖向相交归同一横排，排间按上缘、排内按左缘）
        var pending = new List<int>(bands.Count);
        for (int i = 0; i < bands.Count; i++) pending.Add(i);

        var rows = new List<List<int>>();
        while (pending.Count > 0)
        {
            var row = new List<int> { pending[0] };
            pending.RemoveAt(0);
            bool grew = true;
            while (grew)
            {
                grew = false;
                for (int k = pending.Count - 1; k >= 0; k--)
                {
                    int cand = pending[k];
                    var candBand = bands[cand];
                    for (int r = 0; r < row.Count; r++)
                    {
                        var rowBand = bands[row[r]];
                        if (BandsOverlapY(in rowBand, in candBand))
                        {
                            row.Add(cand);
                            pending.RemoveAt(k);
                            grew = true;
                            break;
                        }
                    }
                }
            }
            rows.Add(row);
        }

        rows.Sort((a, b) => RowTopOf(bands, a).CompareTo(RowTopOf(bands, b)));

        int seq = 0;
        foreach (var row in rows)
        {
            row.Sort((a, b) => bands[a].RealLeft.CompareTo(bands[b].RealLeft));
            foreach (int bandIdx in row)
            {
                foreach (int wordIdx in bands[bandIdx].Indices)
                {
                    wordReadingSeq[wordIdx] = seq;
                    seqToWordIndex[seq] = wordIdx;
                    seq++;
                }
            }
        }

        return new OcrTextBandLayout(words, bands, lineMetas, wordReadingSeq, seqToWordIndex, lineIdToBandIndex);
    }

    /// <summary>命中测试：横向零容差，竖向按 <paramref name="claimRadiusPx"/> 与邻行中点切带双重限制。</summary>
    public int HitTestWord(float px, float py, float claimRadiusPx = 6.0f)
    {
        if (_bands.Count == 0) return -1;

        float cap = Math.Max(0.0f, claimRadiusPx);
        int bestBand = -1;
        float bestScore = float.MaxValue;

        for (int i = 0; i < _bands.Count; i++)
        {
            var b = _bands[i];
            if (px < b.RealLeft || px > b.RealRight) continue;
            float t = b.BandTop == float.MinValue ? b.RealTop - cap : Math.Max(b.BandTop, b.RealTop - cap);
            float bot = b.BandBottom == float.MinValue ? b.RealBottom + cap : Math.Min(b.BandBottom, b.RealBottom + cap);
            if (py < t || py > bot) continue;

            bool insideReal = py >= b.RealTop && py <= b.RealBottom;
            float score = (bot - t) * (insideReal ? 0.01f : 1.0f);
            if (score < bestScore)
            {
                bestScore = score;
                bestBand = i;
            }
        }

        if (bestBand < 0) return -1;
        return FindCharIndexInBand(_bands[bestBand], px);
    }

    /// <summary>按阅读顺序返回从 <paramref name="anchorIndex"/> 到 <paramref name="currentIndex"/> 的连续字下标。</summary>
    public List<int> SelectWordSpan(int anchorIndex, int currentIndex)
    {
        var result = new List<int>();
        if (anchorIndex < 0 || anchorIndex >= _words.Count || currentIndex < 0 || currentIndex >= _words.Count)
            return result;

        int s0 = _wordReadingSeq[anchorIndex];
        int s1 = _wordReadingSeq[currentIndex];
        if (s0 < 0 || s1 < 0) return result;

        int lo = Math.Min(s0, s1);
        int hi = Math.Max(s0, s1);
        for (int s = lo; s <= hi; s++)
        {
            int wi = _seqToWordIndex[s];
            if (wi >= 0) result.Add(wi);
        }
        return result;
    }

    /// <summary>
    /// 单击快选词/短语：
    /// - 英文/数字：连续 <c>[A-Za-z0-9_.-]+</c>；
    /// - 中文/其他文字：同行连续非空白/非标点短语（最多 8 字，防误选整段）；
    /// - 标点/空白：仅选自身。
    /// </summary>
    public List<int> SelectTokenAt(int wordIndex)
    {
        var result = new List<int>();
        if (wordIndex < 0 || wordIndex >= _words.Count) return result;

        OcrWordRegion target = _words[wordIndex];
        if (!_lineIdToBandIndex.TryGetValue(target.LineIndex, out int bandIdx))
        {
            result.Add(wordIndex);
            return result;
        }

        List<int> lineIndices = _bands[bandIdx].Indices;
        int pos = lineIndices.IndexOf(wordIndex);
        if (pos < 0)
        {
            result.Add(wordIndex);
            return result;
        }

        TokenClass cls = Classify(target.Text);
        if (cls is TokenClass.Whitespace or TokenClass.Punct)
        {
            result.Add(wordIndex);
            return result;
        }

        int left = pos;
        int right = pos;
        if (cls == TokenClass.AsciiWord)
        {
            while (left > 0 && Classify(_words[lineIndices[left - 1]].Text) == TokenClass.AsciiWord) left--;
            while (right + 1 < lineIndices.Count && Classify(_words[lineIndices[right + 1]].Text) == TokenClass.AsciiWord) right++;
        }
        else
        {
            const int MaxCjkSpan = 8;
            while (left > 0 && right - left + 1 < MaxCjkSpan && Classify(_words[lineIndices[left - 1]].Text) == TokenClass.CjkOrOther) left--;
            while (right + 1 < lineIndices.Count && right - left + 1 < MaxCjkSpan && Classify(_words[lineIndices[right + 1]].Text) == TokenClass.CjkOrOther) right++;
        }

        for (int i = left; i <= right; i++)
            result.Add(lineIndices[i]);
        return result;
    }

    /// <summary>双击快选整行。</summary>
    public List<int> SelectLineAt(int wordIndex)
    {
        if (wordIndex < 0 || wordIndex >= _words.Count) return new List<int>();
        int lineId = _words[wordIndex].LineIndex;
        if (!_lineIdToBandIndex.TryGetValue(lineId, out int bandIdx))
            return new List<int> { wordIndex };
        return new List<int>(_bands[bandIdx].Indices);
    }

    /// <summary>获取单个字符/词的边界框。</summary>
    public bool TryGetWordBounds(int wordIndex, out RectangleF bounds)
    {
        if (wordIndex < 0 || wordIndex >= _words.Count)
        {
            bounds = RectangleF.Empty;
            return false;
        }
        bounds = _words[wordIndex].Bounds;
        return true;
    }

    /// <summary>获取指定字所在整行的真实边界框。</summary>
    public bool TryGetLineBounds(int wordIndex, out RectangleF bounds)
    {
        if (wordIndex < 0 || wordIndex >= _words.Count || !_lineIdToBandIndex.TryGetValue(_words[wordIndex].LineIndex, out int bandIdx))
        {
            bounds = RectangleF.Empty;
            return false;
        }
        var b = _bands[bandIdx];
        bounds = RectangleF.FromLTRB(b.RealLeft, b.RealTop, b.RealRight, b.RealBottom);
        return true;
    }

    /// <summary>把选中的字下标按同行合并为高亮条带列表，并拼接选中原文。</summary>
    public List<TextHighlightRun> MergeToRuns(IReadOnlyList<int>? wordIndices, out string text)
    {
        var runs = new List<TextHighlightRun>();
        if (wordIndices == null || wordIndices.Count == 0)
        {
            text = string.Empty;
            return runs;
        }

        // 去重并按阅读顺序排序
        var sorted = new List<int>(wordIndices.Count);
        var seen = new HashSet<int>();
        for (int i = 0; i < wordIndices.Count; i++)
        {
            int wi = wordIndices[i];
            if (wi >= 0 && wi < _words.Count && seen.Add(wi))
                sorted.Add(wi);
        }
        if (sorted.Count == 0)
        {
            text = string.Empty;
            return runs;
        }

        sorted.Sort((a, b) => _wordReadingSeq[a].CompareTo(_wordReadingSeq[b]));

        var sb = new StringBuilder();
        int prevLine = _words[sorted[0]].LineIndex;
        RectangleF curRect = _words[sorted[0]].Bounds;
        sb.Append(_words[sorted[0]].Text);

        for (int i = 1; i < sorted.Count; i++)
        {
            OcrWordRegion w = _words[sorted[i]];
            if (w.LineIndex == prevLine)
            {
                curRect = RectangleF.Union(curRect, w.Bounds);
                sb.Append(w.Text);
            }
            else
            {
                runs.Add(CreateRun(prevLine, curRect));
                prevLine = w.LineIndex;
                curRect = w.Bounds;
                sb.Append('\n').Append(w.Text);
            }
        }
        runs.Add(CreateRun(prevLine, curRect));

        text = sb.ToString();
        return runs;
    }

    private TextHighlightRun CreateRun(int lineIndex, RectangleF rect)
    {
        if (_lineMetas.TryGetValue(lineIndex, out LineMeta meta) && meta.Polygon != null && MathF.Abs(meta.SkewAngleDeg) > 3.0f)
        {
            // 若选中的是整行倾斜文字，直接使用行多边形；局部选中时回退水平子框或投影多边形
            if (_lineIdToBandIndex.TryGetValue(lineIndex, out int bandIdx))
            {
                var band = _bands[bandIdx];
                float fullW = Math.Max(1.0f, band.RealRight - band.RealLeft);
                float t0 = Math.Clamp((rect.Left - band.RealLeft) / fullW, 0.0f, 1.0f);
                float t1 = Math.Clamp((rect.Right - band.RealLeft) / fullW, 0.0f, 1.0f);
                PointF[] p = meta.Polygon;
                PointF topL = Lerp(p[0], p[1], t0);
                PointF topR = Lerp(p[0], p[1], t1);
                PointF botR = Lerp(p[3], p[2], t1);
                PointF botL = Lerp(p[3], p[2], t0);
                return new TextHighlightRun(rect, new[] { topL, topR, botR, botL }, meta.SkewAngleDeg);
            }
        }

        return new TextHighlightRun(rect);
    }

    private int FindCharIndexInBand(WordLineBand band, float px)
    {
        int best = -1;
        float bestDist = float.MaxValue;
        foreach (int idx in band.Indices)
        {
            RectangleF b = _words[idx].Bounds;
            if (px >= b.Left && px <= b.Right) return idx;
            float dist = px < b.Left ? b.Left - px : px - b.Right;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = idx;
            }
        }
        return best;
    }

    private enum TokenClass
    {
        Whitespace,
        Punct,
        AsciiWord,
        CjkOrOther,
    }

    private static TokenClass Classify(string s)
    {
        if (string.IsNullOrEmpty(s)) return TokenClass.Whitespace;
        char c = s[0];
        if (char.IsWhiteSpace(c)) return TokenClass.Whitespace;
        if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '_' or '.' or '-')
            return TokenClass.AsciiWord;
        if (char.IsPunctuation(c) || char.IsSymbol(c))
            return TokenClass.Punct;
        return TokenClass.CjkOrOther;
    }

    private static float ComputeSkewAngleDeg(PointF[]? poly)
    {
        if (poly == null || poly.Length < 4) return 0.0f;
        float dx = poly[1].X - poly[0].X;
        float dy = poly[1].Y - poly[0].Y;
        if (MathF.Abs(dx) < 1e-4f && MathF.Abs(dy) < 1e-4f) return 0.0f;
        return MathF.Atan2(dy, dx) * (180.0f / MathF.PI);
    }

    private static PointF Lerp(PointF a, PointF b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static bool BandsOverlapX(in WordLineBand a, in WordLineBand b)
        => a.RealLeft < b.RealRight && b.RealLeft < a.RealRight;

    private static bool BandsOverlapY(in WordLineBand a, in WordLineBand b)
        => a.RealTop < b.RealBottom && b.RealTop < a.RealBottom;

    private static float RowTopOf(List<WordLineBand> bands, List<int> bandIndices)
    {
        float top = float.MaxValue;
        foreach (int i in bandIndices)
            if (bands[i].RealTop < top) top = bands[i].RealTop;
        return top;
    }
}
