using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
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
    bool IsBold);

public sealed record GroupedTextBlock(
    RectangleF Bounds,
    IReadOnlyList<OcrLineRegion> Lines,
    string CombinedText,
    bool IsVertical,
    float AngleDeg,
    TextAlign Alignment,
    float MedianLineHeight,
    TextBlockStyle Style);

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
        public required float LineThickness { get; init; }
        public required TextBlockStyle Style { get; init; }
    }

    public static TextGroupingResult Build(int[] pixels, int width, int height, IReadOnlyList<OcrLineRegion> lines)
    {
        var fullMask = new byte[width * height];
        var maskBoxes = new List<Rectangle>(lines.Count);
        var analyzed = new List<LineAnalysis>(lines.Count);

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            var b = RectangleF.Intersect(line.Bounds, new RectangleF(0, 0, width, height));
            if (b.Width < 3f || b.Height < 3f) continue;

            bool isVertical = b.Height > b.Width * 1.8f && line.Text.Trim().Length >= 2;
            float angleDeg = EstimateAngleDeg(line.Polygon, isVertical);
            // 使用真实多边形边长（旋转后 AABB 高度会严重虚高，导致字号暴涨与重叠）
            var (polyW, polyH, polyCx, polyCy) = MeasurePolygonDimensions(line.Polygon, b, isVertical);
            float lineThickness = isVertical ? polyW : polyH;
            var layoutRect = new RectangleF(polyCx - polyW * 0.5f, polyCy - polyH * 0.5f, polyW, polyH);

            var (style, maskRect) = ExtractStrokeMaskAndStyle(pixels, width, height, line, b, lineThickness, fullMask);
            if (maskRect.Width > 0 && maskRect.Height > 0)
                maskBoxes.Add(maskRect);

            analyzed.Add(new LineAnalysis
            {
                Region = line,
                Bounds = b,
                LayoutRect = layoutRect,
                MaskRect = maskRect,
                IsVertical = isVertical,
                AngleDeg = angleDeg,
                LineThickness = lineThickness,
                Style = style,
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
            var ordered = isVert
                ? list.OrderByDescending(l => l.Bounds.Left + l.Bounds.Width * 0.5f).ThenBy(l => l.Bounds.Top).ToList()
                : list.OrderBy(l => l.Bounds.Top + l.Bounds.Height * 0.5f).ThenBy(l => l.Bounds.Left).ToList();

            RectangleF union = ordered[0].LayoutRect;
            for (int k = 1; k < ordered.Count; k++)
                union = RectangleF.Union(union, ordered[k].LayoutRect);

            // 若整块带明显倾角，用每行未旋转尺寸估算真实排版框，避免 AABB 虚高
            float avgAngle = ordered.Average(o => o.AngleDeg);
            if (MathF.Abs(avgAngle) < 3.5f) avgAngle = 0f;
            if (MathF.Abs(avgAngle) >= 3.5f && ordered.Count == 1)
            {
                union = ordered[0].LayoutRect;
            }
            else if (MathF.Abs(avgAngle) >= 3.5f)
            {
                // 多行倾斜块：宽取最大行宽，高按未旋转行高总和加行距估算，居中于整组质心
                float maxW = ordered.Max(o => o.LayoutRect.Width);
                float totalH = ordered.Sum(o => o.LayoutRect.Height) * 1.18f;
                float cx = ordered.Average(o => o.LayoutRect.Left + o.LayoutRect.Width * 0.5f);
                float cy = ordered.Average(o => o.LayoutRect.Top + o.LayoutRect.Height * 0.5f);
                union = new RectangleF(cx - maxW * 0.5f, cy - totalH * 0.5f, maxW, totalH);
            }

            string combined = JoinTexts(ordered.Select(o => o.Region.Text.Trim()), isVert);
            if (string.IsNullOrWhiteSpace(combined)) continue;

            var sortedH = ordered.Select(o => o.LineThickness).OrderBy(v => v).ToArray();
            float medianH = sortedH[sortedH.Length / 2];

            var alignment = DetectAlignment(ordered, union, isVert);
            var dominantStyle = PickDominantStyle(ordered);

            blocks.Add(new GroupedTextBlock(
                union,
                ordered.Select(o => o.Region).ToList(),
                combined,
                isVert,
                avgAngle,
                alignment,
                medianH,
                dominantStyle));
        }

        blocks = blocks.OrderBy(b => b.Bounds.Top).ThenBy(b => b.Bounds.Left).ToList();
        return new TextGroupingResult(blocks, fullMask, maskBoxes);
    }

    private static (float Width, float Height, float CenterX, float CenterY) MeasurePolygonDimensions(
        PointF[]? poly, RectangleF fallback, bool isVertical)
    {
        if (poly == null || poly.Length < 4)
            return (fallback.Width, fallback.Height, fallback.Left + fallback.Width * 0.5f, fallback.Top + fallback.Height * 0.5f);

        static float EdgeLen(PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            return MathF.Sqrt(dx * dx + dy * dy);
        }

        float w = (EdgeLen(poly[0], poly[1]) + EdgeLen(poly[3], poly[2])) * 0.5f;
        float h = (EdgeLen(poly[0], poly[3]) + EdgeLen(poly[1], poly[2])) * 0.5f;
        float cx = (poly[0].X + poly[1].X + poly[2].X + poly[3].X) * 0.25f;
        float cy = (poly[0].Y + poly[1].Y + poly[2].Y + poly[3].Y) * 0.25f;
        if (w < 3f || h < 3f)
            return (fallback.Width, fallback.Height, fallback.Left + fallback.Width * 0.5f, fallback.Top + fallback.Height * 0.5f);

        if (isVertical && w > h) return (h, w, cx, cy);
        return (w, h, cx, cy);
    }

    private static float EstimateAngleDeg(PointF[]? poly, bool isVertical)
    {
        if (poly == null || poly.Length < 4) return 0f;
        float dx, dy;
        if (isVertical)
        {
            // 竖排取右侧/左侧长边
            dx = poly[3].X - poly[0].X;
            dy = poly[3].Y - poly[0].Y;
            float deg = MathF.Atan2(dy, dx) * (180f / MathF.PI) - 90f;
            deg = NormalizeAngle(deg);
            return MathF.Abs(deg) < 3.5f ? 0f : Math.Clamp(deg, -45f, 45f);
        }
        dx = poly[1].X - poly[0].X;
        dy = poly[1].Y - poly[0].Y;
        if (dx * dx + dy * dy < 16f) return 0f;
        float angle = NormalizeAngle(MathF.Atan2(dy, dx) * (180f / MathF.PI));
        return MathF.Abs(angle) < 3.5f ? 0f : Math.Clamp(angle, -45f, 45f);
    }

    private static float NormalizeAngle(float deg)
    {
        while (deg > 90f) deg -= 180f;
        while (deg < -90f) deg += 180f;
        return deg;
    }

    private static unsafe (TextBlockStyle Style, Rectangle MaskRect) ExtractStrokeMaskAndStyle(
        int[] pixels, int width, int height, OcrLineRegion line, RectangleF bounds, float lineThickness, byte[] fullMask)
    {
        int dilateR = Math.Clamp((int)MathF.Round(lineThickness * 0.14f), 4, 10);
        int ringPad = Math.Clamp((int)MathF.Round(lineThickness * 0.2f), 3, 8);
        int margin = ringPad + dilateR + 2;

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

        // 外扩允许掩膜区（绝不越出多边形 + dilateR + 2）
        using var polyGuard = new Mat();
        using var guardKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(dilateR * 2 + 3, dilateR * 2 + 3));
        Cv2.Dilate(polyMask, polyGuard, guardKernel);

        // 采样环（poly 外扩 ringPad 且不在 poly 内）
        using var ringOuter = new Mat();
        using var ringKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(ringPad * 2 + 1, ringPad * 2 + 1));
        Cv2.Dilate(polyMask, ringOuter, ringKernel);

        var bgR = new List<int>(128);
        var bgG = new List<int>(128);
        var bgB = new List<int>(128);
        byte* pPoly = (byte*)polyMask.DataPointer;
        int polyStep = (int)polyMask.Step();
        byte* pRing = (byte*)ringOuter.DataPointer;
        int ringStep = (int)ringOuter.Step();

        for (int y = 0; y < rh; y++)
        {
            int py = (ry0 + y) * width;
            byte* mRow = pPoly + y * polyStep;
            byte* rRow = pRing + y * ringStep;
            for (int x = 0; x < rw; x++)
            {
                if (mRow[x] == 0 && rRow[x] != 0)
                {
                    int argb = pixels[py + rx0 + x];
                    bgR.Add((argb >> 16) & 0xFF);
                    bgG.Add((argb >> 8) & 0xFF);
                    bgB.Add(argb & 0xFF);
                }
            }
        }

        float medBgR = bgR.Count > 0 ? Median(bgR) : 255f;
        float medBgG = bgG.Count > 0 ? Median(bgG) : 255f;
        float medBgB = bgB.Count > 0 ? Median(bgB) : 255f;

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
                thresh = Math.Clamp(p25 + (p90 - p25) * 0.34f, 22f, 75f);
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

        // 3. 从未膨胀的精确墨迹中反推字色、描边与粗细
        var style = ExtractStyle(pixels, width, rx0, ry0, rw, rh, inkMask, polyArea, inkCount, medBgR, medBgG, medBgB, lineThickness);

        // 4. 对墨迹做形态学小闭运算 + 适量膨胀（覆盖抗锯齿边缘与投影），并用 polyGuard 严格限幅
        using var dilated = new Mat();
        using var closeK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));
        Cv2.MorphologyEx(inkMask, dilated, MorphTypes.Close, closeK);
        // 海报/描边字稍加膨胀防止残留一圈黑边或色晕
        int finalR = style.HasStroke ? Math.Min(14, dilateR + 3) : dilateR;
        using var dilateK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(finalR * 2 + 1, finalR * 2 + 1));
        Cv2.Dilate(dilated, dilated, dilateK);
        // 同步放宽保护区以覆盖真实描边膨胀
        if (finalR > dilateR)
        {
            using var extraGuardK = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(finalR * 2 + 3, finalR * 2 + 3));
            using var extraGuard = new Mat();
            Cv2.Dilate(polyMask, extraGuard, extraGuardK);
            Cv2.BitwiseAnd(dilated, extraGuard, dilated);
        }
        else
        {
            Cv2.BitwiseAnd(dilated, polyGuard, dilated);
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
        float bgR, float bgG, float bgB, float lineThickness)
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

        var coreR = new List<int>(inkCount);
        var coreG = new List<int>(inkCount);
        var coreB = new List<int>(inkCount);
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
                if (cRow[x] != 0)
                {
                    coreR.Add(r); coreG.Add(g); coreB.Add(b);
                }
                else
                {
                    shellR.Add(r); shellG.Add(g); shellB.Add(b);
                }
            }
        }

        // 若腐蚀后芯部太少（细体小字），直接用全部墨迹中位色
        if (coreR.Count < 16)
        {
            var allR = new List<int>(coreR.Count + shellR.Count);
            var allG = new List<int>(coreG.Count + shellG.Count);
            var allB = new List<int>(coreB.Count + shellB.Count);
            allR.AddRange(coreR); allR.AddRange(shellR);
            allG.AddRange(coreG); allG.AddRange(shellG);
            allB.AddRange(coreB); allB.AddRange(shellB);
            byte fr = (byte)Median(allR);
            byte fg = (byte)Median(allG);
            byte fb = (byte)Median(allB);
            bool isBoldSmall = polyArea > 0 && (float)inkCount / polyArea > 0.34f;
            return new TextBlockStyle(new SKColor(fr, fg, fb), false, SKColors.Transparent, 0f, isBoldSmall);
        }

        float fR = Median(coreR), fG = Median(coreG), fB = Median(coreB);
        var fillColor = new SKColor((byte)Math.Clamp(fR, 0, 255), (byte)Math.Clamp(fG, 0, 255), (byte)Math.Clamp(fB, 0, 255));
        bool isBold = polyArea > 0 && (float)inkCount / polyArea > 0.33f;

        if (shellR.Count >= Math.Max(20, coreR.Count / 3))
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
                return new TextBlockStyle(fillColor, true, strokeColor, strokeW, true);
            }
        }

        return new TextBlockStyle(fillColor, false, SKColors.Transparent, 0f, isBold);
    }

    private static bool CanMerge(LineAnalysis a, LineAnalysis b, int[] pixels, int imgW, int imgH)
    {
        if (a.IsVertical != b.IsVertical) return false;
        if (MathF.Abs(a.AngleDeg - b.AngleDeg) > 5f) return false;

        float ratio = a.LineThickness / Math.Max(1f, b.LineThickness);
        if (ratio < 0.65f || ratio > 1.55f) return false;

        float cDist = RgbDist(
            a.Style.FillColor.Red, a.Style.FillColor.Green, a.Style.FillColor.Blue,
            b.Style.FillColor.Red, b.Style.FillColor.Green, b.Style.FillColor.Blue);
        if (cDist > 85f) return false;

        if (!a.IsVertical)
        {
            var top = a.LayoutRect.Top <= b.LayoutRect.Top ? a.LayoutRect : b.LayoutRect;
            var bot = a.LayoutRect.Top <= b.LayoutRect.Top ? b.LayoutRect : a.LayoutRect;
            float maxH = MathF.Max(top.Height, bot.Height);
            float minH = MathF.Min(top.Height, bot.Height);
            float vGap = bot.Top - top.Bottom;
            if (vGap > maxH * 0.85f || vGap < -minH * 0.30f) return false;

            float hOverlap = MathF.Min(top.Right, bot.Right) - MathF.Max(top.Left, bot.Left);
            float minW = MathF.Min(top.Width, bot.Width);
            bool leftAligned = MathF.Abs(top.Left - bot.Left) <= maxH * 1.1f;
            bool centerAligned = MathF.Abs((top.Left + top.Right) * 0.5f - (bot.Left + bot.Right) * 0.5f) <= maxH * 1.1f;
            bool rightAligned = MathF.Abs(top.Right - bot.Right) <= maxH * 1.1f;
            if (hOverlap < minW * 0.25f && !leftAligned && !centerAligned && !rightAligned)
                return false;

            // 倾斜行暂跳过轴对齐分隔线检测（避免斜线误判为分隔线）
            if (MathF.Abs(a.AngleDeg) < 3.5f && vGap >= 4f && HasSeparatorLine(pixels, imgW, imgH, true,
                    (int)MathF.Max(top.Left, bot.Left), (int)MathF.Min(top.Right, bot.Right),
                    (int)top.Bottom, (int)bot.Top))
                return false;

            return true;
        }
        else
        {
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
            if (prevLum >= 0f && std < 14f && MathF.Abs(mean - prevLum) > 42f)
                return true;
            prevLum = mean;
        }
        return false;
    }

    private static string JoinTexts(IEnumerable<string> parts, bool isVertical)
    {
        string result = "";
        foreach (var raw in parts)
        {
            string p = raw.Trim();
            if (p.Length == 0) continue;
            if (result.Length == 0) { result = p; continue; }
            if (isVertical)
            {
                result += p;
                continue;
            }
            char prev = result[^1];
            char next = p[0];
            bool needsSpace = IsLatinOrDigit(prev) && IsLatinOrDigit(next);
            result += needsSpace ? (" " + p) : p;
        }
        return result;
    }

    private static bool IsLatinOrDigit(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
           || c is ',' or '.' or '!' or '?' or ':' or ';' or '-' or ')';

    private static TextAlign DetectAlignment(IReadOnlyList<LineAnalysis> lines, RectangleF union, bool isVert)
    {
        if (isVert || lines.Count < 2) return TextAlign.Left;
        float leftSpread = lines.Max(l => l.Bounds.Left) - lines.Min(l => l.Bounds.Left);
        float rightSpread = lines.Max(l => l.Bounds.Right) - lines.Min(l => l.Bounds.Right);
        float centerSpread = lines.Max(l => l.Bounds.Left + l.Bounds.Width * 0.5f)
                           - lines.Min(l => l.Bounds.Left + l.Bounds.Width * 0.5f);
        if (centerSpread < leftSpread * 0.65f && centerSpread < rightSpread * 0.65f)
            return TextAlign.Center;
        if (rightSpread < leftSpread * 0.55f && rightSpread < union.Width * 0.12f)
            return TextAlign.Right;
        return TextAlign.Left;
    }

    private static TextBlockStyle PickDominantStyle(IReadOnlyList<LineAnalysis> lines)
    {
        return lines.OrderByDescending(l => l.Region.Text.Length).First().Style;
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
}
