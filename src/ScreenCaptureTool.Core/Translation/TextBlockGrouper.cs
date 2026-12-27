using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using OpenCvSharp;
using ScreenCaptureTool.Core.Capture;
using SkiaSharp;

namespace ScreenCaptureTool.Core.Translation;

public enum TextAlign
{
    Left,
    Center,
    Right
}

public sealed record TextBlockStyle(
    SKColor FillColor,
    bool HasStroke,
    SKColor StrokeColor,
    float StrokeWidthPx,
    bool IsBold,
    int FontWeight = 400,
    float MeasuredInkHeightPx = 0f,
    float StrokeWidthRatio = 0f);

public sealed record GroupedTextBlock(
    RectangleF Bounds,
    IReadOnlyList<OcrLineRegion> Lines,
    string CombinedText,
    bool IsVertical,
    float AngleDeg,
    TextAlign Alignment,
    float MedianLineHeight,
    TextBlockStyle Style,
    bool HasLeadingIcon = false,
    Rectangle MaskRect = default);

public sealed record TextGroupingResult(
    IReadOnlyList<GroupedTextBlock> Blocks,
    byte[] FullMask,
    IReadOnlyList<Rectangle> MaskBoxes);

/// <summary>
/// 基于 OCR 行框与多边形生成精准笔画掩膜、提取原文色彩/描边/倾角风格，
/// 并将同段落/气泡的多行文字聚类为整块以供整段翻译与自然排版。
/// </summary>
public static class TextBlockGrouper
{
    private sealed class LineAnalysis
    {
        public required OcrLineRegion Region { get; init; }
        public required RectangleF Bounds { get; init; }
        public required RectangleF LayoutRect { get; init; }
        public required Rectangle MaskRect { get; init; }
        public required bool IsVertical { get; init; }
        public required float AngleDeg { get; init; }
        public required float RawAngleDeg { get; init; }
        public required float LineThickness { get; init; }
        public required TextBlockStyle Style { get; init; }
        public required bool HasLeadingIcon { get; init; }
    }

    public static TextGroupingResult Build(int[] pixels, int width, int height, IReadOnlyList<OcrLineRegion> lines)
    {
        var fullMask = new byte[width * height];
        var maskBoxes = new List<Rectangle>(lines.Count);
        var analyzed = new List<LineAnalysis>(lines.Count);

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            string trimmedText = line.Text.Trim();
            if (string.IsNullOrEmpty(trimmedText)) continue;
            var b = RectangleF.Intersect(line.Bounds, new RectangleF(0, 0, width, height));
            if (b.Width < 3f || b.Height < 3f) continue;

            bool isVertical = b.Height > b.Width * 1.8f && trimmedText.Length >= 2;
            float rawAngleDeg = OrientedGeometry.EstimateRawAngleDeg(line.Polygon, isVertical);
            float angleDeg = MathF.Abs(rawAngleDeg) < OrientedGeometry.MinTiltAngleDeg ? 0f : rawAngleDeg;
            // 使用真实多边形边长（旋转后 AABB 高度会严重虚高，导致字号暴涨与重叠）
            var (polyW, polyH, polyCx, polyCy) = OrientedGeometry.MeasurePolygonDimensions(line.Polygon, b, isVertical);
            float lineThickness = isVertical ? polyW : polyH;
            var layoutRect = new RectangleF(polyCx - polyW * 0.5f, polyCy - polyH * 0.5f, polyW, polyH);

            // 过滤极小噪点与不可翻译文本（URL / 域名 / 邮箱 / 纯数字符号），避免污染掩膜或被错误翻译
            if ((b.Width < 10f && b.Height < 8f) || (lineThickness < 7f && trimmedText.Length <= 2))
                continue;
            if (IsNonTranslatableText(trimmedText))
                continue;

            bool hasLeadingIcon = TryTrimLeadingIcon(pixels, width, height, line, b, lineThickness, rawAngleDeg, isVertical, trimmedText,
                out var effectiveBounds, out var effectivePoly);
            OcrLineRegion effectiveLine = line;
            var effectiveLayoutRect = layoutRect;
            if (hasLeadingIcon)
            {
                b = effectiveBounds;
                effectiveLayoutRect = RectangleF.FromLTRB(effectiveBounds.Left, layoutRect.Top, layoutRect.Right, layoutRect.Bottom);
                effectiveLine = new OcrLineRegion
                {
                    Text = line.Text,
                    Bounds = effectiveBounds,
                    Score = line.Score,
                    LineIndex = line.LineIndex,
                    Polygon = effectivePoly,
                    CharX = line.CharX,
                };
            }

            var (style, maskRect) = ExtractStrokeMaskAndStyle(pixels, width, height, effectiveLine, b, lineThickness, rawAngleDeg, isVertical, trimmedText, fullMask);
            if (maskRect.Width > 0 && maskRect.Height > 0)
                maskBoxes.Add(maskRect);

            analyzed.Add(new LineAnalysis
            {
                Region = effectiveLine,
                Bounds = b,
                LayoutRect = effectiveLayoutRect,
                MaskRect = maskRect,
                IsVertical = isVertical,
                AngleDeg = angleDeg,
                RawAngleDeg = rawAngleDeg,
                LineThickness = lineThickness,
                Style = style,
                HasLeadingIcon = hasLeadingIcon,
            });
        }

        if (analyzed.Count == 0)
            return new TextGroupingResult(Array.Empty<GroupedTextBlock>(), fullMask, maskBoxes);

        // 并查集聚类（横排段落 / 竖排气泡列）
        int n = analyzed.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) parent[rb] = ra; }

        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                if (CanMerge(analyzed[i], analyzed[j], pixels, width, height))
                    Union(i, j);
            }
        }

        var groups = new Dictionary<int, List<LineAnalysis>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out var list))
            {
                list = new List<LineAnalysis>();
                groups[r] = list;
            }
            list.Add(analyzed[i]);
        }

        var blocks = new List<GroupedTextBlock>(groups.Count);
        foreach (var list in groups.Values)
        {
            bool isVert = list.Count(l => l.IsVertical) > list.Count / 2;
            float wSum = list.Sum(o => MathF.Max(1f, o.LayoutRect.Width));
            float avgAngle = list.Sum(o => o.RawAngleDeg * MathF.Max(1f, o.LayoutRect.Width)) / wSum;
            if (MathF.Abs(avgAngle) < OrientedGeometry.MinTiltAngleDeg) avgAngle = 0f;

            List<LineAnalysis> ordered;
            if (isVert)
            {
                ordered = list.OrderByDescending(l => l.Bounds.Left + l.Bounds.Width * 0.5f).ThenBy(l => l.Bounds.Top).ToList();
            }
            else if (MathF.Abs(avgAngle) >= OrientedGeometry.MinTiltAngleDeg)
            {
                float ox = list[0].LayoutRect.Left + list[0].LayoutRect.Width * 0.5f;
                float oy = list[0].LayoutRect.Top + list[0].LayoutRect.Height * 0.5f;
                ordered = list
                    .Select(l => (Item: l, Span: OrientedGeometry.ProjectToLocal(l.Region.Polygon, l.Bounds, ox, oy, avgAngle)))
                    .OrderBy(x => x.Span.CenterV)
                    .ThenBy(x => x.Span.MinU)
                    .Select(x => x.Item)
                    .ToList();
            }
            else
            {
                ordered = list.OrderBy(l => l.Bounds.Top + l.Bounds.Height * 0.5f).ThenBy(l => l.Bounds.Left).ToList();
            }

            RectangleF union;
            if (MathF.Abs(avgAngle) >= OrientedGeometry.MinTiltAngleDeg)
            {
                // 将组内全部多边形顶点投到 -avgAngle 局部坐标系取精确 [minU..maxU, minV..maxV]，消除末行短句导致的质心偏左
                union = OrientedGeometry.ComputeOrientedBounds(ordered.Select(o => o.Region).ToList(), avgAngle);
            }
            else
            {
                union = ordered[0].LayoutRect;
                for (int k = 1; k < ordered.Count; k++)
                    union = RectangleF.Union(union, ordered[k].LayoutRect);
            }

            var alignment = DetectAlignment(ordered, union, isVert, avgAngle);
            var rawTexts = ordered.Select(o => o.Region.Text.Trim()).ToList();
            bool preferSpaceSeparator = false;
            if (!isVert && alignment == TextAlign.Center && ordered.Count >= 3)
            {
                var lengths = rawTexts.Select(t => t.Length).OrderBy(v => v).ToArray();
                int maxLen = lengths[^1];
                int medianLen = lengths[lengths.Length / 2];
                bool hasInternalSentenceEnd = false;
                for (int k = 0; k < rawTexts.Count - 1; k++)
                {
                    string rt = rawTexts[k];
                    if (rt.Length > 0 && rt[^1] is '。' or '！' or '？' or '.' or '!' or '?')
                    {
                        hasInternalSentenceEnd = true;
                        break;
                    }
                }
                bool anyHasInnerSpace = rawTexts.Any(t => t.Contains(' ') || t.Contains('\u3000'));
                if (maxLen <= 20 && !hasInternalSentenceEnd && (anyHasInnerSpace || medianLen <= 10))
                    preferSpaceSeparator = true;
            }

            string combined = CleanOcrText(JoinTexts(rawTexts, isVert, preferSpaceSeparator));
            if (string.IsNullOrWhiteSpace(combined)) continue;

            var sortedH = ordered.Select(o => o.LineThickness).OrderBy(v => v).ToArray();
            float medianH = sortedH[sortedH.Length / 2];

            var dominantStyle = PickDominantStyle(ordered);

            Rectangle maskUnion = Rectangle.Empty;
            foreach (var o in ordered)
            {
                if (o.MaskRect.Width > 0 && o.MaskRect.Height > 0)
                    maskUnion = maskUnion.IsEmpty ? o.MaskRect : Rectangle.Union(maskUnion, o.MaskRect);
            }
            if (maskUnion.IsEmpty)
                maskUnion = Rectangle.Round(union);

            blocks.Add(new GroupedTextBlock(
                union,
                ordered.Select(o => o.Region).ToList(),
                combined,
                isVert,
                avgAngle,
                alignment,
                medianH,
                dominantStyle,
                HasLeadingIcon: ordered.Any(o => o.HasLeadingIcon),
                MaskRect: maskUnion));
        }

        blocks = blocks.OrderBy(b => b.Bounds.Top).ThenBy(b => b.Bounds.Left).ToList();
        return new TextGroupingResult(blocks, fullMask, maskBoxes);
    }

    /// <summary>
    /// 仅基于 DET 四点框快速生成笔画擦除掩膜（跳过文本样式采样与聚类），
    /// 供背景修复与 OCR REC 识别阶段并行提前起跑。
    /// </summary>
    public static (byte[] FullMask, List<Rectangle> MaskBoxes) BuildMaskOnly(
        int[] pixels, int width, int height, IReadOnlyList<OcrLineRegion> detBoxes)
    {
        var fullMask = new byte[width * height];
        var maskBoxes = new List<Rectangle>(detBoxes.Count);
        var imageRect = new RectangleF(0, 0, width, height);

        for (int i = 0; i < detBoxes.Count; i++)
        {
            var line = detBoxes[i];
            var b = RectangleF.Intersect(line.Bounds, imageRect);
            if (b.Width < 3f || b.Height < 3f) continue;
            if (b.Width < 10f && b.Height < 8f) continue;

            bool isVertical = b.Height > b.Width * 1.8f;
            float rawAngleDeg = OrientedGeometry.EstimateRawAngleDeg(line.Polygon, isVertical);
            var (polyW, polyH, _, _) = OrientedGeometry.MeasurePolygonDimensions(line.Polygon, b, isVertical);
            float lineThickness = isVertical ? polyW : polyH;

            var (_, maskRect) = ExtractStrokeMaskAndStyle(
                pixels, width, height, line, b, lineThickness, rawAngleDeg, isVertical, string.Empty, fullMask, skipStyle: true);
            if (maskRect.Width > 0 && maskRect.Height > 0)
                maskBoxes.Add(maskRect);
        }

        return (fullMask, maskBoxes);
    }

    private static unsafe (TextBlockStyle Style, Rectangle MaskRect) ExtractStrokeMaskAndStyle(
        int[] pixels, int width, int height, OcrLineRegion line, RectangleF bounds, float lineThickness,
        float rawAngleDeg, bool isVertical, string trimmedText, byte[] fullMask, bool skipStyle = false)
    {
        int dilateR = lineThickness <= 11.5f
            ? 2
            : Math.Clamp((int)MathF.Round(lineThickness * 0.18f), 3, 14);
        int extR = lineThickness >= 18f ? Math.Clamp((int)MathF.Round(lineThickness * 0.22f), 4, 14) : 0;
        int margin = Math.Max(dilateR + 6, extR + dilateR + 2);

        int rx0 = Math.Max(0, (int)MathF.Floor(bounds.Left) - margin);
        int ry0 = Math.Max(0, (int)MathF.Floor(bounds.Top) - margin);
        int rx1 = Math.Min(width, (int)MathF.Ceiling(bounds.Right) + margin);
        int ry1 = Math.Min(height, (int)MathF.Ceiling(bounds.Bottom) + margin);
        int rw = rx1 - rx0;
        int rh = ry1 - ry0;
        if (rw < 4 || rh < 4)
            return (new TextBlockStyle(SKColors.Black, false, SKColors.White, 0f, false), Rectangle.Empty);

        // 1. 构造精确多边形区域（无多边形时退回矩形）
        using var polyMask = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
        if (line.Polygon != null && line.Polygon.Length >= 3)
        {
            var pts = line.Polygon.Select(p => new OpenCvSharp.Point(
                Math.Clamp((int)MathF.Round(p.X) - rx0, 0, rw - 1),
                Math.Clamp((int)MathF.Round(p.Y) - ry0, 0, rh - 1))).ToArray();
            Cv2.FillConvexPoly(polyMask, pts, Scalar.White);
        }
        else
        {
            int bx0 = Math.Clamp((int)MathF.Floor(bounds.Left) - rx0, 0, rw - 1);
            int by0 = Math.Clamp((int)MathF.Floor(bounds.Top) - ry0, 0, rh - 1);
            int bx1 = Math.Clamp((int)MathF.Ceiling(bounds.Right) - rx0, bx0 + 1, rw);
            int by1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom) - ry0, by0 + 1, rh);
            Cv2.Rectangle(polyMask, new Rect(bx0, by0, bx1 - bx0, by1 - by0), Scalar.White, -1);
        }

        // 紧贴多边形外缘 2px 采样ring，防止越过细胶囊边框（如 TORONTO）采到相反背景色
        using var ringOuter = new Mat();
        using var ringKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(5, 5));
        Cv2.Dilate(polyMask, ringOuter, ringKernel);

        byte* pPoly = (byte*)polyMask.DataPointer;
        int polyStep = (int)polyMask.Step();
        byte* pRing = (byte*)ringOuter.DataPointer;
        int ringStep = (int)ringOuter.Step();

        var (outR, outG, outB, outStd) = SampleRingMedianAndStd(pixels, width, rx0, ry0, rw, rh, pPoly, polyStep, pRing, ringStep, innerRim: false);
        float medBgR = outR, medBgG = outG, medBgB = outB;
        bool usedPillSafeRim = false;

        // 若外缘方差过大（紧贴高对比边框/胶囊），或字号较大的实心反色底板容器（如黑底白字框），回退到多边形 2px 内缘采样
        if (outStd > 35f || lineThickness >= 16f)
        {
            using var ringInner = new Mat();
            Cv2.Erode(polyMask, ringInner, ringKernel);
            byte* pInner = (byte*)ringInner.DataPointer;
            int innerStep = (int)ringInner.Step();
            var (inR, inG, inB, inStd) = SampleRingMedianAndStd(pixels, width, rx0, ry0, rw, rh, pPoly, polyStep, pInner, innerStep, innerRim: true);
            bool isSolidInvertedContainer = RgbDist(inR, inG, inB, outR, outG, outB) >= 75f && inStd <= 42f;
            if ((outStd > 35f && inStd < outStd) || isSolidInvertedContainer)
            {
                medBgR = inR; medBgG = inG; medBgB = inB;
                usedPillSafeRim = true;
                dilateR = Math.Clamp((int)MathF.Round(lineThickness * 0.10f), 2, 5);
                extR = 0;
            }
        }

        // 外扩允许掩膜区（若走胶囊保护内缘，严格限幅在 polyMask 内避免吃掉细边框）
        using var polyGuard = new Mat();
        if (usedPillSafeRim)
        {
            polyMask.CopyTo(polyGuard);
        }
        else
        {
            using var guardKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(dilateR * 2 + 3, dilateR * 2 + 3));
            Cv2.Dilate(polyMask, polyGuard, guardKernel);
        }

        // 2. 在多边形内部计算距外环背景色的色距分布，精准分离笔画与背景缝隙
        var dists = new List<float>(rw * rh / 2);
        var distMap = new float[rw * rh];
        int polyArea = 0;
        for (int y = 0; y < rh; y++)
        {
            int py = (ry0 + y) * width;
            byte* mRow = pPoly + y * polyStep;
            int rowOff = y * rw;
            for (int x = 0; x < rw; x++)
            {
                if (mRow[x] == 0) continue;
                polyArea++;
                int argb = pixels[py + rx0 + x];
                float dr = ((argb >> 16) & 0xFF) - medBgR;
                float dg = ((argb >> 8) & 0xFF) - medBgG;
                float db = (argb & 0xFF) - medBgB;
                float d = MathF.Sqrt(dr * dr + dg * dg + db * db);
                distMap[rowOff + x] = d;
                dists.Add(d);
            }
        }

        bool useFullPolyFallback = false;
        float thresh = 32f;
        if (dists.Count > 16)
        {
            dists.Sort();
            float p25 = dists[dists.Count / 4];
            float p90 = dists[Math.Min(dists.Count - 1, (int)(dists.Count * 0.90f))];
            if (p90 < 24f)
            {
                // 背景与文字极为接近（如复杂低对比），保守用整个多边形作为掩膜
                useFullPolyFallback = true;
            }
            else
            {
                float pctFactor = lineThickness <= 18f ? 0.22f : 0.34f;
                float minThresh = lineThickness <= 18f ? 18f : 22f;
                thresh = Math.Clamp(p25 + (p90 - p25) * pctFactor, minThresh, 75f);
            }
        }
        else
        {
            useFullPolyFallback = true;
        }

        using var inkMask = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
        byte* pInk = (byte*)inkMask.DataPointer;
        int inkStep = (int)inkMask.Step();
        int inkCount = 0;
        for (int y = 0; y < rh; y++)
        {
            byte* mRow = pPoly + y * polyStep;
            byte* iRow = pInk + y * inkStep;
            int rowOff = y * rw;
            for (int x = 0; x < rw; x++)
            {
                if (mRow[x] == 0) continue;
                if (useFullPolyFallback || distMap[rowOff + x] >= thresh)
                {
                    iRow[x] = 255;
                    inkCount++;
                }
            }
        }

        // 若背景极其复杂导致几乎整框被标成墨，回退整框多边形防止漏字
        if (polyArea > 0 && inkCount < Math.Max(8, polyArea * 0.04f))
        {
            polyMask.CopyTo(inkMask);
            inkCount = polyArea;
        }

        // 3. 从未膨胀的精确墨迹中反推字色、描边、真实墨高与距离变换字重（DET 早起跑阶段可跳过样式采样）
        var style = skipStyle
            ? new TextBlockStyle(SKColors.Black, false, SKColors.White, 0f, false)
            : ExtractStyle(pixels, width, rx0, ry0, rw, rh, inkMask, polyArea, inkCount,
                medBgR, medBgG, medBgB, lineThickness, line.Polygon, bounds, rawAngleDeg, isVertical, trimmedText);

        // 3b. 对大字号（>=24px），沿多边形外有限范围内做 8 连通笔画追踪，补齐下沉尾钩/升部（如 y/g/p/j）
        using var grownPolyMask = polyMask.Clone();
        if (extR > 0 && !useFullPolyFallback)
        {
            using var extGuard = new Mat();
            using var extK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(extR * 2 + 1, extR * 2 + 1));
            Cv2.Dilate(polyMask, extGuard, extK);
            byte* pExtG = (byte*)extGuard.DataPointer;
            int extGStep = (int)extGuard.Step();
            byte* pGrown = (byte*)grownPolyMask.DataPointer;
            int grownStep = (int)grownPolyMask.Step();

            var queue = new Queue<(int x, int y, byte sr, byte sg, byte sb)>(64);
            for (int y = 0; y < rh; y++)
            {
                int py = (ry0 + y) * width;
                byte* iRow = pInk + y * inkStep;
                byte* mRow = pPoly + y * polyStep;
                for (int x = 0; x < rw; x++)
                {
                    if (iRow[x] == 0 || mRow[x] == 0) continue;
                    // 仅将紧邻多边形外边界的墨迹像素作为种子（携带局部字色，兼容单行双色标题如黑字+紫字下沉尾钩）
                    bool nearEdge = (x > 0 && pPoly[y * polyStep + x - 1] == 0)
                                 || (x + 1 < rw && pPoly[y * polyStep + x + 1] == 0)
                                 || (y > 0 && pPoly[(y - 1) * polyStep + x] == 0)
                                 || (y + 1 < rh && pPoly[(y + 1) * polyStep + x] == 0);
                    if (nearEdge)
                    {
                        int sArgb = pixels[py + rx0 + x];
                        queue.Enqueue((x, y, (byte)((sArgb >> 16) & 0xFF), (byte)((sArgb >> 8) & 0xFF), (byte)(sArgb & 0xFF)));
                    }
                }
            }

            float fillR = style.FillColor.Red, fillG = style.FillColor.Green, fillB = style.FillColor.Blue;
            int step = lineThickness >= 36f ? 2 : 1;
            float fillTol = lineThickness >= 36f ? 95f : 58f;
            while (queue.Count > 0)
            {
                var (cx, cy, sr, sg, sb) = queue.Dequeue();
                for (int dy = -step; dy <= step; dy++)
                {
                    int ny = cy + dy;
                    if (ny < 0 || ny >= rh) continue;
                    int py = (ry0 + ny) * width;
                    for (int dx = -step; dx <= step; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx;
                        if (nx < 0 || nx >= rw) continue;
                        if (pExtG[ny * extGStep + nx] == 0) continue;
                        if (pInk[ny * inkStep + nx] != 0) continue;

                        int argb = pixels[py + rx0 + nx];
                        int pr = (argb >> 16) & 0xFF;
                        int pg = (argb >> 8) & 0xFF;
                        int pb = argb & 0xFF;
                        if (RgbDist(pr, pg, pb, medBgR, medBgG, medBgB) < thresh) continue;
                        if (RgbDist(pr, pg, pb, fillR, fillG, fillB) > fillTol
                            && RgbDist(pr, pg, pb, sr, sg, sb) > fillTol) continue;

                        pInk[ny * inkStep + nx] = 255;
                        pGrown[ny * grownStep + nx] = 255;
                        queue.Enqueue((nx, ny, sr, sg, sb));
                    }
                }
            }
        }

        // 4. 对墨迹做形态学小闭运算 + 适量膨胀（覆盖抗锯齿边缘与投影），并用保护区严格限幅
        using var dilated = new Mat();
        using var closeK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));
        Cv2.MorphologyEx(inkMask, dilated, MorphTypes.Close, closeK);
        // 海报/描边字稍加膨胀防止残留一圈黑边或色晕（胶囊保护模式严禁外扩吃掉边框）
        int finalR = usedPillSafeRim ? dilateR : (style.HasStroke ? Math.Min(16, dilateR + 3) : dilateR);
        using var dilateK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(finalR * 2 + 1, finalR * 2 + 1));
        Cv2.Dilate(dilated, dilated, dilateK);
        if (usedPillSafeRim)
        {
            Cv2.BitwiseAnd(dilated, polyMask, dilated);
        }
        else if (finalR > dilateR || extR > 0)
        {
            using var finalGuardK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(finalR * 2 + 3, finalR * 2 + 3));
            using var finalGuard = new Mat();
            Cv2.Dilate(grownPolyMask, finalGuard, finalGuardK);
            Cv2.BitwiseAnd(dilated, finalGuard, dilated);
        }
        else
        {
            Cv2.BitwiseAnd(dilated, polyGuard, dilated);
        }

        // 边缘感知膨胀止步：阻止多边形外侧的膨胀像素吃进斜边色块边界或邻近图标（✔ / 📞 / ✉ / 📍）
        if (!usedPillSafeRim && !useFullPolyFallback)
        {
            byte* pDilGuard = (byte*)dilated.DataPointer;
            int dgStep = (int)dilated.Step();
            byte* pGrownGuard = (byte*)grownPolyMask.DataPointer;
            int ggStep = (int)grownPolyMask.Step();
            float fillR = style.FillColor.Red, fillG = style.FillColor.Green, fillB = style.FillColor.Blue;
            float strokeR = style.StrokeColor.Red, strokeG = style.StrokeColor.Green, strokeB = style.StrokeColor.Blue;
            bool hasStroke = style.HasStroke;
            for (int y = 0; y < rh; y++)
            {
                int py = (ry0 + y) * width;
                byte* dRow = pDilGuard + y * dgStep;
                byte* gRow = pGrownGuard + y * ggStep;
                byte* iRow = pInk + y * inkStep;
                for (int x = 0; x < rw; x++)
                {
                    if (dRow[x] == 0 || gRow[x] != 0 || iRow[x] != 0) continue;
                    int argb = pixels[py + rx0 + x];
                    int pr = (argb >> 16) & 0xFF;
                    int pg = (argb >> 8) & 0xFF;
                    int pb = argb & 0xFF;
                    if (RgbDist(pr, pg, pb, medBgR, medBgG, medBgB) > 42f
                        && RgbDist(pr, pg, pb, fillR, fillG, fillB) > 68f
                        && (!hasStroke || RgbDist(pr, pg, pb, strokeR, strokeG, strokeB) > 68f))
                    {
                        // 兼容混色行（如黑字+紫字）：若 ±2px 内紧邻同色墨迹像素，保留抗锯齿边缘
                        bool nearMatchingInk = false;
                        int ny0 = Math.Max(0, y - 2), ny1 = Math.Min(rh - 1, y + 2);
                        int nx0 = Math.Max(0, x - 2), nx1 = Math.Min(rw - 1, x + 2);
                        for (int ny = ny0; ny <= ny1 && !nearMatchingInk; ny++)
                        {
                            byte* niRow = pInk + ny * inkStep;
                            int npy = (ry0 + ny) * width;
                            for (int nx = nx0; nx <= nx1; nx++)
                            {
                                if (niRow[nx] == 0) continue;
                                int nArgb = pixels[npy + rx0 + nx];
                                if (RgbDist(pr, pg, pb, (nArgb >> 16) & 0xFF, (nArgb >> 8) & 0xFF, nArgb & 0xFF) <= 68f)
                                {
                                    nearMatchingInk = true;
                                    break;
                                }
                            }
                        }
                        if (!nearMatchingInk)
                            dRow[x] = 0;
                    }
                }
            }
        }

        // 写入全局掩膜并计算紧凑包围盒
        byte* pDil = (byte*)dilated.DataPointer;
        int dilStep = (int)dilated.Step();
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < rh; y++)
        {
            int gy = ry0 + y;
            int rowOff = gy * width;
            byte* dRow = pDil + y * dilStep;
            for (int x = 0; x < rw; x++)
            {
                if (dRow[x] == 0) continue;
                int gx = rx0 + x;
                fullMask[rowOff + gx] = 255;
                if (gx < minX) minX = gx;
                if (gx > maxX) maxX = gx;
                if (gy < minY) minY = gy;
                if (gy > maxY) maxY = gy;
            }
        }

        var rect = maxX >= minX && maxY >= minY
            ? Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1)
            : Rectangle.Empty;

        return (style, rect);
    }

    private static unsafe TextBlockStyle ExtractStyle(
        int[] pixels, int imgW, int rx0, int ry0, int rw, int rh,
        Mat inkMask, int polyArea, int inkCount,
        float bgR, float bgG, float bgB, float lineThickness,
        PointF[]? poly, RectangleF bounds, float rawAngleDeg, bool isVertical, string trimmedText)
    {
        if (inkCount < 6)
            return new TextBlockStyle(PickContrastingColor(bgR, bgG, bgB), false, SKColors.Transparent, 0f, false);

        // 腐蚀出文字芯部：芯部=主字色，外圈壳=可能存在的描边
        using var core = new Mat();
        int erodeSize = lineThickness >= 36f ? 5 : 3;
        using var erodeK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(erodeSize, erodeSize));
        Cv2.Erode(inkMask, core, erodeK);

        byte* pInk = (byte*)inkMask.DataPointer;
        int inkStep = (int)inkMask.Step();
        byte* pCore = (byte*)core.DataPointer;
        int coreStep = (int)core.Step();

        var coreSamples = new List<(int r, int g, int b, float dist)>(inkCount);
        var allSamples = new List<(int r, int g, int b, float dist)>(inkCount);
        var shellR = new List<int>(inkCount);
        var shellG = new List<int>(inkCount);
        var shellB = new List<int>(inkCount);

        for (int y = 0; y < rh; y++)
        {
            int rowOff = (ry0 + y) * imgW;
            byte* iRow = pInk + y * inkStep;
            byte* cRow = pCore + y * coreStep;
            for (int x = 0; x < rw; x++)
            {
                if (iRow[x] == 0) continue;
                int argb = pixels[rowOff + rx0 + x];
                int r = (argb >> 16) & 0xFF;
                int g = (argb >> 8) & 0xFF;
                int b = argb & 0xFF;
                float dist = RgbDist(r, g, b, bgR, bgG, bgB);
                allSamples.Add((r, g, b, dist));
                if (cRow[x] != 0)
                {
                    coreSamples.Add((r, g, b, dist));
                }
                else
                {
                    shellR.Add(r); shellG.Add(g); shellB.Add(b);
                }
            }
        }

        // 荧光笔高亮条等「双峰背景混入墨迹」检测：
        // 外环采到白底时，黄色荧光笔与白底色距 > 阈值，会导致荧光带连同黑字一起进入 inkMask/coreSamples；
        // 常规描边字在腐蚀后的芯部只有单一填充色（分位差小），而荧光笔+文字在芯部同时存在亮底与深字（分位差极大）。
        float inkRatio = polyArea > 0 ? (float)inkCount / polyArea : 0f;
        bool floodedHighlight = false;
        float lowBandDist = 0f, highBandDist = 0f;
        if (coreSamples.Count >= 48)
        {
            coreSamples.Sort((a, b) => a.dist.CompareTo(b.dist));
            float cp35 = coreSamples[(int)(coreSamples.Count * 0.35f)].dist;
            float cp93 = coreSamples[Math.Min(coreSamples.Count - 1, (int)(coreSamples.Count * 0.93f))].dist;
            if (cp93 - cp35 >= 110f)
            {
                floodedHighlight = true;
                lowBandDist = cp35;
                highBandDist = cp93;
            }
        }
        if (!floodedHighlight && inkRatio > 0.45f && allSamples.Count >= 64)
        {
            allSamples.Sort((a, b) => a.dist.CompareTo(b.dist));
            float p40 = allSamples[(int)(allSamples.Count * 0.40f)].dist;
            float p93 = allSamples[Math.Min(allSamples.Count - 1, (int)(allSamples.Count * 0.93f))].dist;
            if (p93 - p40 >= 110f)
            {
                floodedHighlight = true;
                lowBandDist = p40;
                highBandDist = p93;
            }
        }

        // 细体小字与抗锯齿边缘会导致全量中位色严重偏向背景色（如白字发蓝、黑字发棕）；
        // 按距背景色距离排序后取高纯度分位段（粗体取芯部 50%–85%，细体取全部墨迹 72%–95%）。
        bool hasThickCore = !floodedHighlight && lineThickness >= 22f && coreSamples.Count >= 48;
        float fR, fG, fB;
        if (floodedHighlight)
            (fR, fG, fB) = MedianBandByDistance(allSamples, 0.86f, 0.97f);
        else if (hasThickCore)
            (fR, fG, fB) = MedianBandByDistance(coreSamples, 0.50f, 0.85f);
        else
            (fR, fG, fB) = MedianBandByDistance(allSamples, 0.72f, 0.95f);

        // 细体小字反抗锯齿去背景混色，恢复 crisp 纯白/纯黑等高纯度字色
        if (!floodedHighlight && !hasThickCore && lineThickness < 20f)
        {
            float aaAlpha = Math.Clamp((20f - lineThickness) / 20f * 0.34f, 0.10f, 0.30f);
            float inv = 1f - aaAlpha;
            fR = Math.Clamp((fR - aaAlpha * bgR) / inv, 0f, 255f);
            fG = Math.Clamp((fG - aaAlpha * bgG) / inv, 0f, 255f);
            fB = Math.Clamp((fB - aaAlpha * bgB) / inv, 0f, 255f);
        }

        var fillColor = new SKColor((byte)Math.Clamp(fR, 0, 255), (byte)Math.Clamp(fG, 0, 255), (byte)Math.Clamp(fB, 0, 255));

        // 构建纯字形掩膜（荧光笔行剔除高亮带只留纯文字笔画），精准测量真实墨高与距离变换笔画宽度
        Mat? pureGlyphMask = null;
        try
        {
            Mat glyphMask = inkMask;
            if (floodedHighlight)
            {
                float splitThresh = (lowBandDist + highBandDist) * 0.52f;
                pureGlyphMask = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
                byte* pPure = (byte*)pureGlyphMask.DataPointer;
                int pureStep = (int)pureGlyphMask.Step();
                for (int y = 0; y < rh; y++)
                {
                    int rowOff = (ry0 + y) * imgW;
                    byte* iRow = pInk + y * inkStep;
                    byte* oRow = pPure + y * pureStep;
                    for (int x = 0; x < rw; x++)
                    {
                        if (iRow[x] == 0) continue;
                        int argb = pixels[rowOff + rx0 + x];
                        int r = (argb >> 16) & 0xFF;
                        int g = (argb >> 8) & 0xFF;
                        int b = argb & 0xFF;
                        if (RgbDist(r, g, b, bgR, bgG, bgB) >= splitThresh)
                            oRow[x] = 255;
                    }
                }
                glyphMask = pureGlyphMask;
            }

            float measuredInkH = MeasureInkHeightPx(glyphMask, rx0, ry0, poly, bounds, rawAngleDeg, isVertical, lineThickness, trimmedText);
            var (fontWeight, strokeRatio) = MeasureStrokeWeight(glyphMask, measuredInkH, lineThickness, inkRatio, floodedHighlight);
            bool isBold = fontWeight >= 650;

            if (hasThickCore && shellR.Count >= Math.Max(20, coreSamples.Count / 3))
            {
                float sR = Median(shellR), sG = Median(shellG), sB = Median(shellB);
                float coreToShell = RgbDist(fR, fG, fB, sR, sG, sB);
                float shellToBg = RgbDist(sR, sG, sB, bgR, bgG, bgB);
                float coreToBg = RgbDist(fR, fG, fB, bgR, bgG, bgB);

                // 关键抗锯齿过滤：普通字体的抗锯齿边缘色总是落在 FillColor <-> BgColor 线段上！
                // 计算壳中位色到 Fill-Bg 线段的垂直距离；只有明显偏离混色线（或反超端点亮度）的才是真外描边。
                float vx = bgR - fR, vy = bgG - fG, vz = bgB - fB;
                float vLen2 = vx * vx + vy * vy + vz * vz;
                float tProj = vLen2 > 1f
                    ? Math.Clamp(((sR - fR) * vx + (sG - fG) * vy + (sB - fB) * vz) / vLen2, 0f, 1f)
                    : 0f;
                float px = fR + vx * tProj, py = fG + vy * tProj, pz = fB + vz * tProj;
                float perpDist = RgbDist(sR, sG, sB, px, py, pz);

                float fillLum = 0.299f * fR + 0.587f * fG + 0.114f * fB;
                float bgLum = 0.299f * bgR + 0.587f * bgG + 0.114f * bgB;
                float shellLum = 0.299f * sR + 0.587f * sG + 0.114f * sB;
                bool outsideEndpoint = shellLum < MathF.Min(fillLum, bgLum) - 22f
                                    || shellLum > MathF.Max(fillLum, bgLum) + 22f;

                // 且普通文字壳若只是混色，其亮度常介于芯与底之间；真描边要么显著偏离混色线，要么反超两端亮度
                if (coreToShell >= 68f && shellToBg >= 38f && coreToBg >= 25f && (perpDist >= 34f || outsideEndpoint))
                {
                    var strokeColor = new SKColor((byte)Math.Clamp(sR, 0, 255), (byte)Math.Clamp(sG, 0, 255), (byte)Math.Clamp(sB, 0, 255));
                    float strokeW = Math.Clamp(lineThickness * 0.08f, 1.8f, 4.5f);
                    int strokeWeight = Math.Max(700, fontWeight);
                    return new TextBlockStyle(fillColor, true, strokeColor, strokeW, true, strokeWeight, measuredInkH, strokeRatio);
                }
            }

            return new TextBlockStyle(fillColor, false, SKColors.Transparent, 0f, isBold, fontWeight, measuredInkH, strokeRatio);
        }
        finally
        {
            pureGlyphMask?.Dispose();
        }
    }

    private static unsafe float MeasureInkHeightPx(
        Mat glyphMask, int rx0, int ry0, PointF[]? poly, RectangleF bounds,
        float rawAngleDeg, bool isVertical, float lineThickness, string text)
    {
        if (isVertical)
            return lineThickness * 0.80f;

        int rh = glyphMask.Rows;
        int rw = glyphMask.Cols;
        byte* pMask = (byte*)glyphMask.DataPointer;
        int step = (int)glyphMask.Step();

        float cx = bounds.Left + bounds.Width * 0.5f;
        float cy = bounds.Top + bounds.Height * 0.5f;
        if (poly != null && poly.Length >= 4)
        {
            cx = (poly[0].X + poly[1].X + poly[2].X + poly[3].X) * 0.25f;
            cy = (poly[0].Y + poly[1].Y + poly[2].Y + poly[3].Y) * 0.25f;
        }

        bool tilted = MathF.Abs(rawAngleDeg) >= OrientedGeometry.MinTiltAngleDeg;
        float rad = -rawAngleDeg * (MathF.PI / 180f);
        float sin = tilted ? MathF.Sin(rad) : 0f;
        float cos = tilted ? MathF.Cos(rad) : 1f;

        int halfRange = (int)MathF.Ceiling(MathF.Max(lineThickness * 0.9f, rh * 0.65f)) + 4;
        int histLen = halfRange * 2 + 1;
        var hist = histLen <= 1024 ? stackalloc int[histLen] : new int[histLen];
        int total = 0;

        for (int y = 0; y < rh; y++)
        {
            byte* row = pMask + y * step;
            float dy = (ry0 + y) - cy;
            for (int x = 0; x < rw; x++)
            {
                if (row[x] == 0) continue;
                float v = tilted ? ((rx0 + x) - cx) * sin + dy * cos : dy;
                int bin = (int)MathF.Round(v) + halfRange;
                if ((uint)bin < (uint)histLen)
                {
                    hist[bin]++;
                    total++;
                }
            }
        }

        if (total < 12)
            return lineThickness * 0.80f;

        int peak = 0;
        for (int b = 0; b < histLen; b++)
            if (hist[b] > peak) peak = hist[b];

        // 2.5% - 97.5% CDF 去除极小噪点
        int loTarget = (int)(total * 0.025f);
        int hiTarget = (int)(total * 0.975f);
        int acc = 0, loBin = 0, hiBin = histLen - 1;
        bool gotLo = false;
        for (int b = 0; b < histLen; b++)
        {
            acc += hist[b];
            if (!gotLo && acc >= loTarget) { loBin = b; gotLo = true; }
            if (acc >= hiTarget) { hiBin = b; break; }
        }
        float span95 = MathF.Max(1f, hiBin - loBin + 1);

        // 主体字高（过滤顶部音标/帽符与底部点等稀疏行）
        int rowThresh = Math.Max(1, (int)(peak * 0.20f));
        int coreMin = histLen, coreMax = -1;
        for (int b = 0; b < histLen; b++)
        {
            if (hist[b] >= rowThresh)
            {
                if (b < coreMin) coreMin = b;
                if (b > coreMax) coreMax = b;
            }
        }
        float coreSpan = coreMax >= coreMin ? (coreMax - coreMin + 1) : span95;

        int letters = 0, upperOrCjk = 0;
        foreach (char c in text)
        {
            if (char.IsLetter(c))
            {
                letters++;
                if (char.IsUpper(c) || c >= '\u4E00') upperOrCjk++;
            }
        }
        bool isMostlyUpperOrCjk = letters > 0 && (float)upperOrCjk / letters >= 0.65f;

        return isMostlyUpperOrCjk
            ? Math.Clamp(coreSpan, lineThickness * 0.52f, lineThickness * 0.96f)
            : Math.Clamp(MathF.Max(coreSpan * 1.15f, span95 * 0.88f), lineThickness * 0.50f, lineThickness * 0.92f);
    }

    private static unsafe (int Weight, float StrokeRatio) MeasureStrokeWeight(
        Mat glyphMask, float measuredInkH, float lineThickness, float inkRatio, bool floodedHighlight)
    {
        if (lineThickness < 14f || glyphMask.Rows < 4 || glyphMask.Cols < 4)
            return ((!floodedHighlight && inkRatio > 0.34f) ? 700 : 400, 0f);

        using var dist = new Mat();
        Cv2.DistanceTransform(glyphMask, dist, DistanceTypes.L2, DistanceTransformMasks.Mask3);

        int rows = dist.Rows;
        int cols = dist.Cols;
        float* pDist = (float*)dist.DataPointer;
        int stepFloats = (int)(dist.Step() / sizeof(float));

        var ridges = new List<float>(rows * cols / 8);
        for (int y = 1; y < rows - 1; y++)
        {
            float* prev = pDist + (y - 1) * stepFloats;
            float* curr = pDist + y * stepFloats;
            float* next = pDist + (y + 1) * stepFloats;
            for (int x = 1; x < cols - 1; x++)
            {
                float d = curr[x];
                if (d < 0.9f) continue;
                // 使用严格局部极大值（排除笔边斜坡处的平顶像素，如 1-1-1 导致距离中位数塌缩为 1px）
                bool ridgeH = (d > curr[x - 1] && d >= curr[x + 1]) || (d >= curr[x - 1] && d > curr[x + 1]);
                bool ridgeV = (d > prev[x] && d >= next[x]) || (d >= prev[x] && d > next[x]);
                if (ridgeH || ridgeV)
                    ridges.Add(d);
            }
        }

        if (ridges.Count < 8)
            return ((!floodedHighlight && inkRatio > 0.34f) ? 700 : 400, 0f);

        ridges.Sort();
        float ridgeD = ridges[Math.Clamp((int)(ridges.Count * 0.55f), 0, ridges.Count - 1)];
        float strokePx = MathF.Max(1.5f, 2f * ridgeD);
        float strokeRatio = strokePx / MathF.Max(8f, measuredInkH);

        int weight;
        if (measuredInkH < 32f)
        {
            // 正文/UI 中小字号下 2D 距离变换存在像素量化抖动：避免常规正文被误判为 300 极细发虚或 900 过黑
            weight = strokeRatio switch
            {
                < 0.170f => 400,
                < 0.220f => 600,
                _ => 700,
            };
        }
        else
        {
            weight = strokeRatio switch
            {
                < 0.070f => 300,
                < 0.112f => 400,
                < 0.138f => 600,
                < 0.185f => 700,
                _ => 800,
            };
        }
        return (weight, strokeRatio);
    }

    private static bool CanMerge(LineAnalysis a, LineAnalysis b, int[] pixels, int imgW, int imgH)
    {
        if (a.IsVertical != b.IsVertical) return false;
        if (MathF.Abs(a.RawAngleDeg - b.RawAngleDeg) > 5.5f) return false;

        float ratio = a.LineThickness / Math.Max(1f, b.LineThickness);
        if (ratio < 0.55f || ratio > 1.80f) return false;

        float cDist = RgbDist(
            a.Style.FillColor.Red, a.Style.FillColor.Green, a.Style.FillColor.Blue,
            b.Style.FillColor.Red, b.Style.FillColor.Green, b.Style.FillColor.Blue);
        if (cDist > 85f) return false;

        if (!a.IsVertical)
        {
            float pairAngle = (a.RawAngleDeg + b.RawAngleDeg) * 0.5f;
            bool tilted = MathF.Abs(pairAngle) >= OrientedGeometry.MinTiltAngleDeg;

            LineAnalysis topLA, botLA;
            float topL, topR, topB, topH, botL, botR, botT, botH;
            if (tilted)
            {
                float ox = a.LayoutRect.Left + a.LayoutRect.Width * 0.5f;
                float oy = a.LayoutRect.Top + a.LayoutRect.Height * 0.5f;
                var sa = OrientedGeometry.ProjectToLocal(a.Region.Polygon, a.Bounds, ox, oy, pairAngle);
                var sb = OrientedGeometry.ProjectToLocal(b.Region.Polygon, b.Bounds, ox, oy, pairAngle);
                if (sa.CenterV <= sb.CenterV)
                {
                    topLA = a; botLA = b;
                    topL = sa.MinU; topR = sa.MaxU; topB = sa.MaxV; topH = sa.Height;
                    botL = sb.MinU; botR = sb.MaxU; botT = sb.MinV; botH = sb.Height;
                }
                else
                {
                    topLA = b; botLA = a;
                    topL = sb.MinU; topR = sb.MaxU; topB = sb.MaxV; topH = sb.Height;
                    botL = sa.MinU; botR = sa.MaxU; botT = sa.MinV; botH = sa.Height;
                }
            }
            else
            {
                topLA = a.LayoutRect.Top <= b.LayoutRect.Top ? a : b;
                botLA = a.LayoutRect.Top <= b.LayoutRect.Top ? b : a;
                topL = topLA.LayoutRect.Left; topR = topLA.LayoutRect.Right; topB = topLA.LayoutRect.Bottom; topH = topLA.LayoutRect.Height;
                botL = botLA.LayoutRect.Left; botR = botLA.LayoutRect.Right; botT = botLA.LayoutRect.Top; botH = botLA.LayoutRect.Height;
            }

            float topW = topR - topL;
            float botW = botR - botL;
            string topText = topLA.Region.Text.Trim();
            string botText = botLA.Region.Text.Trim();

            // 列表项开头（* / • / 1. 等）、独立前导图标（✔ / 📍）及 UI 行图标前缀必须单独成块，避免图层/菜单多行粘连
            if (StartsWithListMarker(botText)) return false;
            if (botLA.HasLeadingIcon || topLA.HasLeadingIcon) return false;
            if (StartsWithUiRowPrefix(botText)) return false;
            if (topText.EndsWith(" fx", StringComparison.OrdinalIgnoreCase)) return false;

            float maxH = MathF.Max(topH, botH);
            float minH = MathF.Min(topH, botH);
            float vGap = botT - topB;
            // UI 侧栏/菜单/表单项间距通常 >= 0.38*maxH，真实折行段落 <= 0.35*maxH
            if (vGap > maxH * 0.36f || vGap < -minH * 0.30f) return false;

            // 小字号 UI 面板中的短 Title-Case 列表项（如图层列表/菜单项）不跨行合并
            if (!tilted && maxH <= 22f && vGap >= maxH * 0.08f
                && topText.Length <= 24 && botText.Length <= 24
                && IsShortTitleCaseUiItem(topText) && IsShortTitleCaseUiItem(botText))
                return false;

            // 全大写分组标题（PREFERENCES / AGENT / SYSTEM / PROJECTS 等）不并入下方常规项
            if (IsAllCapsLabel(topText) && !IsAllCapsLabel(botText)) return false;

            // 句末标点后若留有明显行距或下行显著缩短，视为独立行而非同段折行
            if (topText.Length > 0 && topText[^1] is '.' or '!' or '?' or '。' or '！' or '？'
                && (vGap >= maxH * 0.25f || (botW < topW * 0.65f && vGap >= maxH * 0.18f)))
                return false;

            float hOverlap = MathF.Min(topR, botR) - MathF.Max(topL, botL);
            float minW = MathF.Min(topW, botW);

            // 允许紧贴的短标题/价格角标对（如 N2M for + 500SQM）使用更宽的字号比阈值
            bool isTightBadgePair = vGap <= minH * 0.28f && vGap >= -minH * 0.30f
                && hOverlap >= minW * 0.60f && cDist <= 50f
                && topText.Length <= 24 && botText.Length <= 24;
            if (!isTightBadgePair && (ratio < 0.65f || ratio > 1.55f))
                return false;

            bool leftAligned = MathF.Abs(topL - botL) <= maxH * 1.1f;
            bool centerAligned = MathF.Abs((topL + topR) * 0.5f - (botL + botR) * 0.5f) <= maxH * 1.1f;
            bool rightAligned = MathF.Abs(topR - botR) <= maxH * 1.1f;
            if (hOverlap < minW * 0.25f && !leftAligned && !centerAligned && !rightAligned)
                return false;

            // 倾斜行暂跳过轴对齐分隔线检测（避免斜线误判为分隔线）
            if (!tilted && vGap >= 4f && HasSeparatorLine(pixels, imgW, imgH, true,
                    (int)MathF.Max(topL, botL), (int)MathF.Min(topR, botR),
                    (int)topB, (int)botT))
                return false;

            return true;
        }
        else
        {
            if (ratio < 0.65f || ratio > 1.55f) return false;
            var left = a.Bounds.Left <= b.Bounds.Left ? a.Bounds : b.Bounds;
            var right = a.Bounds.Left <= b.Bounds.Left ? b.Bounds : a.Bounds;
            float maxW = MathF.Max(left.Width, right.Width);
            float minW = MathF.Min(left.Width, right.Width);
            float hGap = right.Left - left.Right;
            if (hGap > maxW * 0.9f || hGap < -minW * 0.25f) return false;

            float vOverlap = MathF.Min(left.Bottom, right.Bottom) - MathF.Max(left.Top, right.Top);
            float minH = MathF.Min(left.Height, right.Height);
            if (vOverlap < minH * 0.35f) return false;

            if (hGap >= 4f && HasSeparatorLine(pixels, imgW, imgH, false,
                    (int)MathF.Max(left.Top, right.Top), (int)MathF.Min(left.Bottom, right.Bottom),
                    (int)left.Right, (int)right.Left))
                return false;

            return true;
        }
    }

    private static bool HasSeparatorLine(int[] pixels, int imgW, int imgH, bool horizontal,
        int spanStart, int spanEnd, int gapStart, int gapEnd)
    {
        int s0 = Math.Clamp(spanStart, 0, (horizontal ? imgW : imgH) - 1);
        int s1 = Math.Clamp(spanEnd, s0 + 1, horizontal ? imgW : imgH);
        int g0 = Math.Clamp(gapStart + 1, 0, (horizontal ? imgH : imgW) - 1);
        int g1 = Math.Clamp(gapEnd - 1, g0 + 1, horizontal ? imgH : imgW);
        int span = s1 - s0;
        if (span < 12 || g1 <= g0) return false;

        // 采样间距带每一行/列的标准差与邻行突跃：若存在贯穿 85% 宽度且明显异于上下文的实线，视为分隔线
        float prevLum = -1f;
        for (int g = g0; g < g1; g++)
        {
            double sum = 0, sum2 = 0;
            int step = Math.Max(1, span / 32);
            int cnt = 0;
            for (int s = s0; s < s1; s += step)
            {
                int argb = horizontal ? pixels[g * imgW + s] : pixels[s * imgW + g];
                float lum = 0.299f * ((argb >> 16) & 0xFF) + 0.587f * ((argb >> 8) & 0xFF) + 0.114f * (argb & 0xFF);
                sum += lum;
                sum2 += lum * lum;
                cnt++;
            }
            float mean = (float)(sum / cnt);
            float std = MathF.Sqrt(MathF.Max(0f, (float)(sum2 / cnt) - mean * mean));
            if (prevLum >= 0f && ((std < 14f && MathF.Abs(mean - prevLum) > 42f)
                || (span >= 60 && std < 5f && MathF.Abs(mean - prevLum) > 12f)))
                return true;
            prevLum = mean;
        }
        return false;
    }

    private static string JoinTexts(IEnumerable<string> parts, bool isVertical, bool preferSpaceSeparator = false)
    {
        string result = "";
        foreach (var raw in parts)
        {
            string p = LeadingIconGlyphRegex.Replace(raw.Trim(), "");
            if (p.Length == 0) continue;
            if (result.Length == 0) { result = p; continue; }
            if (isVertical)
            {
                result += p;
                continue;
            }
            char prev = result[^1];
            char next = p[0];
            bool needsSpace = preferSpaceSeparator
                           || (IsLatinOrDigit(prev) && IsLatinOrDigit(next))
                           || (IsLatinOrDigit(prev) && next is '*' or '(');
            result += needsSpace ? (" " + p) : p;
        }
        return result;
    }

    private static readonly Regex NumberedListRegex = new(
        @"^(?:\d{1,2}[\.\)、]\s*\S|\(\d{1,2}\))",
        RegexOptions.Compiled);

    private static readonly Regex DigitOConfusionRegex = new(
        @"(?<=\d)O(?=\d)",
        RegexOptions.Compiled);

    private static readonly Regex StuckWordAfterNumberRegex = new(
        @"(?<=[0-9][KMBkmb]?)(?=(?:for|per|and|with|from|into|only)\b)",
        RegexOptions.Compiled);

    internal static bool StartsWithListMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.TrimStart();
        if (t.Length == 0) return false;
        char c = t[0];
        if (c is '*' or '•' or '·' or '▪' or '▸' or '►' or '✓' or '✔' or '★' or '☆'
            or '●' or '○' or '◆' or '◇' or '■' or '□' or '➤' or '➢')
            return true;
        if (c >= '\u2460' && c <= '\u2473') // ①..⑳
            return true;
        if (t.Length >= 2 && (t.StartsWith("- ") || t.StartsWith("– ") || t.StartsWith("— ")))
            return true;
        return NumberedListRegex.IsMatch(t);
    }

    private static readonly Regex LeadingIconGlyphRegex = new(
        @"^[↓↑←→▼▲◆◇▷▽△•·\)〉>›»口□■▪▫○●◎]+\s*(?=[A-Za-z0-9\u4E00-\u9FFF])",
        RegexOptions.Compiled);

    private static bool StartsWithUiRowPrefix(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.TrimStart();
        if (t.Length == 0) return false;
        if (t[0] is ')' or '〉' or '>' or '›' or '»' or '口' or '□' or '○' or '●' or '◎')
            return true;
        if (t.Length >= 3 && t[0] is 'T' or 'Q' && t[1] == ' ' && char.IsUpper(t[2]))
            return true;
        return false;
    }

    private static bool IsShortTitleCaseUiItem(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 24) return false;
        string t = text.Trim();
        if (t.Length == 0 || t[^1] is ',' or '-' or ';' or ':') return false;
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 1 or > 4) return false;
        foreach (var w in words)
        {
            char first = w[0];
            if (char.IsLetter(first))
            {
                if (!char.IsUpper(first)) return false;
            }
            else if (!char.IsDigit(first) && first is not ('T' or 'Q' or '口' or '□' or ')' or '〉'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAllCapsLabel(string s)
    {
        if (s.Length == 0 || s.Length > 24) return false;
        int upper = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c >= 'a' && c <= 'z') return false;
            if (c >= 'A' && c <= 'Z') upper++;
        }
        return upper >= 3;
    }

    private static bool IsNonTranslatableText(string text)
        => TranslationTextFilter.IsNonTranslatablePassthrough(text);

    private static string CleanOcrText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string cleaned = LeadingIconGlyphRegex.Replace(text, "");
        cleaned = DigitOConfusionRegex.Replace(cleaned, "0");
        cleaned = StuckWordAfterNumberRegex.Replace(cleaned, " ");
        cleaned = OcrNaturalFlow.NormalizeMisreadClosingQuote(cleaned);
        return cleaned;
    }

    private static (float R, float G, float B) MedianBandByDistance(List<(int r, int g, int b, float dist)> samples, float lowPct, float highPct)
    {
        if (samples.Count == 0) return (0f, 0f, 0f);
        samples.Sort((a, b) => a.dist.CompareTo(b.dist));
        int n = samples.Count;
        int lo = Math.Clamp((int)(n * lowPct), 0, n - 1);
        int hi = Math.Clamp(Math.Max(lo + 1, (int)(n * highPct)), lo + 1, n);
        int count = hi - lo;
        var rs = new List<int>(count);
        var gs = new List<int>(count);
        var bs = new List<int>(count);
        for (int i = lo; i < hi; i++)
        {
            rs.Add(samples[i].r);
            gs.Add(samples[i].g);
            bs.Add(samples[i].b);
        }
        return (Median(rs), Median(gs), Median(bs));
    }

    private static bool IsLatinOrDigit(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
           || c is ',' or '.' or '!' or '?' or ':' or ';' or '-' or ')';

    private static bool TryTrimLeadingIcon(
        int[] pixels, int width, int height, OcrLineRegion line, RectangleF bounds,
        float lineThickness, float rawAngleDeg, bool isVertical, string trimmedText,
        out RectangleF trimmedBounds, out PointF[]? trimmedPoly)
    {
        trimmedBounds = bounds;
        trimmedPoly = line.Polygon;
        if (isVertical || MathF.Abs(rawAngleDeg) >= OrientedGeometry.MinTiltAngleDeg) return false;
        if (bounds.Width <= lineThickness * 2.5f) return false;

        int x0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, width - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), x0 + 1, width);
        int y0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, height - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), y0 + 1, height);
        int rw = x1 - x0, rh = y1 - y0;
        if (rw < 16 || rh < 6) return false;

        // 采样外环中位背景色
        var bgR = new List<int>(128);
        var bgG = new List<int>(128);
        var bgB = new List<int>(128);
        void AddBgPixel(int gx, int gy)
        {
            if ((uint)gx >= (uint)width || (uint)gy >= (uint)height) return;
            int argb = pixels[gy * width + gx];
            bgR.Add((argb >> 16) & 0xFF);
            bgG.Add((argb >> 8) & 0xFF);
            bgB.Add(argb & 0xFF);
        }
        int stepBgX = Math.Max(1, rw / 24);
        for (int gx = x0; gx < x1; gx += stepBgX)
        {
            AddBgPixel(gx, Math.Max(0, y0 - 2));
            AddBgPixel(gx, Math.Min(height - 1, y1 + 1));
        }
        int stepBgY = Math.Max(1, rh / 8);
        for (int gy = y0; gy < y1; gy += stepBgY)
        {
            AddBgPixel(Math.Max(0, x0 - 2), gy);
            AddBgPixel(Math.Min(width - 1, x1 + 1), gy);
        }
        if (bgR.Count < 8) return false;
        float medBgR = Median(bgR), medBgG = Median(bgG), medBgB = Median(bgB);

        // 仅扫描左侧前导区域
        int scanW = Math.Min(rw, (int)MathF.Ceiling(MathF.Max(lineThickness * 3.0f, rw * 0.35f)));
        var colInk = new int[scanW];
        const float inkTol = 32f;
        for (int x = 0; x < scanW; x++)
        {
            int gx = x0 + x;
            int cnt = 0;
            for (int y = y0; y < y1; y++)
            {
                int argb = pixels[y * width + gx];
                if (RgbDist((argb >> 16) & 0xFF, (argb >> 8) & 0xFF, argb & 0xFF, medBgR, medBgG, medBgB) >= inkTol)
                    cnt++;
            }
            colInk[x] = cnt;
        }
        int lowInkLimit = Math.Max(0, (int)MathF.Floor(rh * 0.15f));

        float cutX = -1f;

        // 检测 1：CTC CharX[0] 明确跳过左侧前导图标区域
        if (line.CharX is { Length: >= 2 })
        {
            float leadShift = line.CharX[0] - bounds.Left;
            if (leadShift >= MathF.Max(8f, lineThickness * 0.50f) && leadShift <= lineThickness * 2.8f)
            {
                int cEnd = Math.Clamp((int)MathF.Floor(line.CharX[0]) - x0, 1, scanW);
                bool hasIconInk = false;
                for (int x = 0; x < cEnd; x++)
                    if (colInk[x] > lowInkLimit) { hasIconInk = true; break; }
                bool hasGapBeforeChar = false;
                int gStart = Math.Max(0, cEnd - Math.Max(4, (int)MathF.Ceiling(lineThickness * 0.4f)));
                for (int x = gStart; x < cEnd; x++)
                    if (colInk[x] <= lowInkLimit) { hasGapBeforeChar = true; break; }

                if (hasIconInk && hasGapBeforeChar)
                    cutX = MathF.Max(bounds.Left, line.CharX[0] - 2f);
            }
        }

        // 检测 2：异色独立图标回退（如紫色 ✔ / 📍 紧邻深灰文字，且首词长度 >= 2 防止误切 "I " / "A "）
        if (cutX < 0f)
        {
            int spIdx = trimmedText.IndexOf(' ');
            int firstTokenLen = spIdx >= 0 ? spIdx : trimmedText.Length;
            if (firstTokenLen >= 2)
            {
                int maxScan = Math.Min(scanW, (int)MathF.Ceiling(MathF.Min(bounds.Width * 0.30f, lineThickness * 2.2f)));
                int runStart = -1, runEnd = -1;
                for (int x = 0; x < maxScan; x++)
                {
                    if (colInk[x] > 0)
                    {
                        if (runStart < 0) runStart = x;
                        runEnd = x;
                    }
                    else if (runStart >= 0)
                    {
                        break;
                    }
                }

                if (runStart >= 0 && (runEnd - runStart + 1) <= lineThickness * 1.45f)
                {
                    int minGap = Math.Max(3, (int)MathF.Ceiling(lineThickness * 0.25f));
                    int textStart = -1;
                    for (int x = runEnd + 1; x < maxScan; x++)
                    {
                        if (colInk[x] > 0) { textStart = x; break; }
                    }
                    if (textStart >= 0 && (textStart - runEnd - 1) >= minGap)
                    {
                        var icR = new List<int>(64);
                        var icG = new List<int>(64);
                        var icB = new List<int>(64);
                        for (int x = runStart; x <= runEnd; x++)
                        {
                            int gx = x0 + x;
                            for (int y = y0; y < y1; y++)
                            {
                                int argb = pixels[y * width + gx];
                                int r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
                                if (RgbDist(r, g, b, medBgR, medBgG, medBgB) >= inkTol)
                                {
                                    icR.Add(r); icG.Add(g); icB.Add(b);
                                }
                            }
                        }

                        var txR = new List<int>(256);
                        var txG = new List<int>(256);
                        var txB = new List<int>(256);
                        int txStepX = Math.Max(1, (rw - textStart) / 60);
                        for (int x = textStart; x < rw; x += txStepX)
                        {
                            int gx = x0 + x;
                            for (int y = y0; y < y1; y++)
                            {
                                int argb = pixels[y * width + gx];
                                int r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
                                if (RgbDist(r, g, b, medBgR, medBgG, medBgB) >= inkTol)
                                {
                                    txR.Add(r); txG.Add(g); txB.Add(b);
                                }
                            }
                        }

                        if (icR.Count >= 4 && txR.Count >= 8)
                        {
                            float iconColR = Median(icR), iconColG = Median(icG), iconColB = Median(icB);
                            float textColR = Median(txR), textColG = Median(txG), textColB = Median(txB);
                            if (RgbDist(iconColR, iconColG, iconColB, textColR, textColG, textColB) >= 42f)
                                cutX = MathF.Max(bounds.Left, x0 + textStart - 1f);
                        }
                    }
                }
            }
        }

        if (cutX <= bounds.Left + 2f || cutX >= bounds.Right - lineThickness) return false;

        trimmedBounds = RectangleF.FromLTRB(cutX, bounds.Top, bounds.Right, bounds.Bottom);
        if (line.Polygon != null && line.Polygon.Length >= 3)
        {
            var clipped = new PointF[line.Polygon.Length];
            for (int i = 0; i < line.Polygon.Length; i++)
                clipped[i] = new PointF(MathF.Max(cutX, line.Polygon[i].X), line.Polygon[i].Y);
            trimmedPoly = clipped;
        }
        return true;
    }

    private static TextAlign DetectAlignment(IReadOnlyList<LineAnalysis> lines, RectangleF union, bool isVert, float angleDeg)
    {
        if (isVert || lines.Count < 2) return TextAlign.Left;
        var regions = new OcrLineRegion[lines.Count];
        for (int i = 0; i < lines.Count; i++) regions[i] = lines[i].Region;
        return DetectAlignmentFromRegions(regions, union, isVert, angleDeg);
    }

    internal static TextAlign DetectAlignmentFromRegions(IReadOnlyList<OcrLineRegion> lines, RectangleF union, bool isVert, float angleDeg)
    {
        if (isVert || lines.Count < 2) return TextAlign.Left;
        float leftSpread, rightSpread, centerSpread;
        if (MathF.Abs(angleDeg) >= OrientedGeometry.MinTiltAngleDeg)
        {
            float ox = union.Left + union.Width * 0.5f;
            float oy = union.Top + union.Height * 0.5f;
            var spans = lines.Select(l => OrientedGeometry.ProjectToLocal(l.Polygon, l.Bounds, ox, oy, angleDeg)).ToList();
            leftSpread = spans.Max(s => s.MinU) - spans.Min(s => s.MinU);
            rightSpread = spans.Max(s => s.MaxU) - spans.Min(s => s.MaxU);
            centerSpread = spans.Max(s => s.CenterU) - spans.Min(s => s.CenterU);
        }
        else
        {
            leftSpread = lines.Max(l => l.Bounds.Left) - lines.Min(l => l.Bounds.Left);
            rightSpread = lines.Max(l => l.Bounds.Right) - lines.Min(l => l.Bounds.Right);
            centerSpread = lines.Max(l => l.Bounds.Left + l.Bounds.Width * 0.5f)
                         - lines.Min(l => l.Bounds.Left + l.Bounds.Width * 0.5f);
        }
        // 左对齐等宽多行存在 1–2px OCR 抖动时绝不误判为居中/右对齐
        if (leftSpread < MathF.Max(8f, union.Width * 0.04f))
            return TextAlign.Left;
        if (centerSpread < leftSpread * 0.65f && centerSpread < rightSpread * 0.65f)
            return TextAlign.Center;
        if (rightSpread < leftSpread * 0.55f && rightSpread < union.Width * 0.12f)
            return TextAlign.Right;
        return TextAlign.Left;
    }

    private static TextBlockStyle PickDominantStyle(IReadOnlyList<LineAnalysis> lines)
    {
        var baseStyle = lines.OrderByDescending(l => l.Region.Text.Length).First().Style;
        if (lines.Count == 1) return baseStyle;

        var inkHs = lines.Select(l => l.Style.MeasuredInkHeightPx).Where(v => v > 4f).OrderBy(v => v).ToList();
        float medianInkH = inkHs.Count > 0 ? inkHs[inkHs.Count / 2] : baseStyle.MeasuredInkHeightPx;

        var weighted = lines
            .Select(l => (Weight: l.Style.FontWeight > 0 ? l.Style.FontWeight : (l.Style.IsBold ? 700 : 400),
                          Ratio: l.Style.StrokeWidthRatio,
                          Len: Math.Max(1, l.Region.Text.Length)))
            .OrderBy(x => x.Weight)
            .ToList();
        int totalLen = weighted.Sum(x => x.Len);
        int acc = 0;
        int medianWeight = weighted[0].Weight;
        float medianRatio = weighted[0].Ratio;
        foreach (var item in weighted)
        {
            acc += item.Len;
            if (acc * 2 >= totalLen)
            {
                medianWeight = item.Weight;
                medianRatio = item.Ratio;
                break;
            }
        }

        return baseStyle with
        {
            FontWeight = medianWeight,
            IsBold = medianWeight >= 650,
            MeasuredInkHeightPx = medianInkH,
            StrokeWidthRatio = medianRatio,
        };
    }

    private static SKColor PickContrastingColor(float r, float g, float b)
    {
        float lum = 0.299f * r + 0.587f * g + 0.114f * b;
        return lum >= 140f ? new SKColor(20, 20, 24) : SKColors.White;
    }

    private static float RgbDist(float r1, float g1, float b1, float r2, float g2, float b2)
    {
        float dr = r1 - r2, dg = g1 - g2, db = b1 - b2;
        return MathF.Sqrt(dr * dr + dg * dg + db * db);
    }

    private static float Median(List<int> values)
    {
        if (values.Count == 0) return 0f;
        values.Sort();
        int mid = values.Count / 2;
        return (values.Count & 1) == 1 ? values[mid] : (values[mid - 1] + values[mid]) * 0.5f;
    }

    private static unsafe (float R, float G, float B, float Std) SampleRingMedianAndStd(
        int[] pixels, int imgW, int rx0, int ry0, int rw, int rh,
        byte* pPoly, int polyStep, byte* pOther, int otherStep, bool innerRim)
    {
        var rs = new List<int>(128);
        var gs = new List<int>(128);
        var bs = new List<int>(128);
        var lums = new List<float>(128);
        for (int y = 0; y < rh; y++)
        {
            int py = (ry0 + y) * imgW;
            byte* mRow = pPoly + y * polyStep;
            byte* oRow = pOther + y * otherStep;
            for (int x = 0; x < rw; x++)
            {
                bool take = innerRim ? (mRow[x] != 0 && oRow[x] == 0) : (mRow[x] == 0 && oRow[x] != 0);
                if (!take) continue;
                int argb = pixels[py + rx0 + x];
                int r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
                rs.Add(r); gs.Add(g); bs.Add(b);
                lums.Add(0.299f * r + 0.587f * g + 0.114f * b);
            }
        }
        if (lums.Count == 0) return (255f, 255f, 255f, 999f);
        double mean = lums.Average();
        float std = MathF.Sqrt((float)lums.Average(v => (v - mean) * (v - mean)));
        return (Median(rs), Median(gs), Median(bs), std);
    }
}
