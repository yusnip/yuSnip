using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using SkiaSharp;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// SkiaSharp 专业风格还原排版渲染器。
/// 复用原文采样字色、描边、粗细、倾角与对齐方式，支持段落自适应断行、二分字号拟合、
/// 竖排 CJK 列排版及复杂背景自动对比描边（无生硬纯色承托板）。
/// </summary>
public static class SkiaTextRenderer
{
    private const float KeepOutPx = 3f;
    private const float LineHeightFactor = 1.18f;

    public static int RenderBlocks(SKBitmap canvasBitmap, IReadOnlyList<GroupedTextBlock> blocks,
        IReadOnlyList<string> translations, string targetLanguage, CancellationToken ct = default)
        => RenderBlocks(canvasBitmap, blocks, translations, targetLanguage, out _, ct);

    public static int RenderBlocks(SKBitmap canvasBitmap, IReadOnlyList<GroupedTextBlock> blocks,
        IReadOnlyList<string> translations, string targetLanguage,
        out List<RenderedTextBlockRect> renderedBlocks, CancellationToken ct = default)
    {
        renderedBlocks = new List<RenderedTextBlockRect>(blocks.Count);
        if (blocks.Count != translations.Count)
            throw new ArgumentException("译文数量与文本块数量不一致。");
        if (blocks.Count == 0) return 0;

        int imgW = canvasBitmap.Width;
        int imgH = canvasBitmap.Height;
        bool targetIsCjk = targetLanguage is "zh" or "cht" or "ja" or "ko";

        using var canvas = new SKCanvas(canvasBitmap);
        int rendered = 0;

        for (int i = 0; i < blocks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string text = (translations[i] ?? string.Empty).Trim();
            if (text.Length == 0) continue;

            var block = blocks[i];
            float pivotX = block.Bounds.Left + block.Bounds.Width * 0.5f;
            float pivotY = block.Bounds.Top + block.Bounds.Height * 0.5f;
            float effectiveAngle = MathF.Abs(block.AngleDeg) >= OrientedGeometry.MinTiltAngleDeg ? block.AngleDeg : 0f;

            var effectiveAlign = ResolveEffectiveAlignment(canvasBitmap, block, blocks, i, imgW, imgH);
            var box = ComputeSmartBox(canvasBitmap, block.Bounds, effectiveAlign, effectiveAngle, blocks, i, imgW, imgH);
            if (box.Width < 6f || box.Height < 6f) continue;

            int reqWeight = block.Style.FontWeight > 0 ? block.Style.FontWeight : (block.Style.IsBold ? 700 : 400);
            using var typeface = ResolveTypeface(targetLanguage, reqWeight, text);
            var (bgMean, bgStd) = SampleBackgroundStats(canvasBitmap, box, pivotX, pivotY, effectiveAngle);

            bool drawVertical = block.IsVertical && targetIsCjk && box.Height > box.Width * 1.4f;
            float inkH = block.Style.MeasuredInkHeightPx;
            float maxFont;
            if (inkH > 4f)
            {
                if (block.Lines.Count == 1)
                {
                    float glyphScale = targetIsCjk ? 0.77f : 0.72f;
                    maxFont = Math.Clamp(inkH / glyphScale, 7.5f, block.MedianLineHeight * 1.15f);
                }
                else
                {
                    maxFont = Math.Clamp(inkH / 0.78f, MathF.Max(7.5f, block.MedianLineHeight * 0.72f), block.MedianLineHeight * 0.92f);
                }
            }
            else
            {
                maxFont = MathF.Max(7.5f, block.MedianLineHeight * 0.85f);
            }
            float minFont = MathF.Min(7f, maxFont);

            canvas.Save();
            if (effectiveAngle != 0f)
            {
                canvas.RotateDegrees(effectiveAngle, pivotX, pivotY);
            }

            RectangleF actualBounds;
            RectangleF[] lineRects;
            if (drawVertical)
            {
                DrawVerticalBlock(canvas, typeface, text, box, block.Style, bgMean, bgStd, minFont, maxFont);
                actualBounds = box;
                lineRects = new[] { box };
            }
            else
            {
                (actualBounds, lineRects) = DrawHorizontalBlock(canvas, typeface, text, box, effectiveAlign,
                    block.Style, bgMean, bgStd, minFont, maxFont, block.Lines.Count);
            }

            canvas.Restore();

            var srcIndices = new int[block.Lines.Count];
            for (int k = 0; k < block.Lines.Count; k++)
                srcIndices[k] = block.Lines[k].LineIndex;
            var boundsPoly = OrientedGeometry.RectToRotatedPolygon(actualBounds, pivotX, pivotY, effectiveAngle);
            var linePolys = new PointF[lineRects.Length][];
            for (int li = 0; li < lineRects.Length; li++)
                linePolys[li] = OrientedGeometry.RectToRotatedPolygon(lineRects[li], pivotX, pivotY, effectiveAngle);
            var worldBounds = effectiveAngle != 0f ? OrientedGeometry.PolygonBounds(boundsPoly) : actualBounds;
            renderedBlocks.Add(new RenderedTextBlockRect(worldBounds, srcIndices, lineRects, text, effectiveAngle, boundsPoly, linePolys));
            rendered++;
        }

        return rendered;
    }

    private static unsafe TextAlign ResolveEffectiveAlignment(SKBitmap bmp, GroupedTextBlock block,
        IReadOnlyList<GroupedTextBlock> all, int selfIdx, int imgW, int imgH)
    {
        if (block.Lines.Count > 1)
            return block.Alignment;

        if (TextBlockGrouper.StartsWithListMarker(block.CombinedText))
            return TextAlign.Left;

        var orig = block.Bounds;
        bool tilted = MathF.Abs(block.AngleDeg) >= OrientedGeometry.MinTiltAngleDeg;
        float pivotX = orig.Left + orig.Width * 0.5f;
        float pivotY = orig.Top + orig.Height * 0.5f;
        float cos = tilted ? MathF.Cos(block.AngleDeg * (MathF.PI / 180f)) : 1f;
        float sin = tilted ? MathF.Sin(block.AngleDeg * (MathF.PI / 180f)) : 0f;

        // 1. 对称受限容器检测（按钮 / 胶囊 / 图标卡片，含倾斜徽章沿自身 ±u 轴探测）
        var (bgMean, _) = SampleBackgroundStats(bmp, orig, pivotX, pivotY, tilted ? block.AngleDeg : 0f);
        float bgR = bgMean.Red, bgG = bgMean.Green, bgB = bgMean.Blue;
        int maxProbe = (int)MathF.Ceiling(MathF.Max(80f, orig.Width * 0.75f));
        float limitL = tilted ? orig.Left - maxProbe : MathF.Max(0f, orig.Left - maxProbe);
        float limitR = tilted ? orig.Right + maxProbe : MathF.Min(imgW, orig.Right + maxProbe);
        for (int j = 0; j < all.Count; j++)
        {
            if (j == selfIdx) continue;
            RectangleF other;
            if (tilted)
            {
                var ob = all[j];
                float ocx = ob.Bounds.Left + ob.Bounds.Width * 0.5f;
                float ocy = ob.Bounds.Top + ob.Bounds.Height * 0.5f;
                float oAng = MathF.Abs(ob.AngleDeg) >= OrientedGeometry.MinTiltAngleDeg ? ob.AngleDeg : 0f;
                var oPoly = OrientedGeometry.RectToRotatedPolygon(ob.Bounds, ocx, ocy, oAng);
                var span = OrientedGeometry.ProjectToLocal(oPoly, ob.Bounds, pivotX, pivotY, block.AngleDeg);
                other = RectangleF.FromLTRB(pivotX + span.MinU, pivotY + span.MinV, pivotX + span.MaxU, pivotY + span.MaxV);
            }
            else
            {
                other = all[j].Bounds;
            }
            if (other.Bottom > orig.Top && other.Top < orig.Bottom)
            {
                if (other.Right <= orig.Left && other.Right > limitL) { limitL = other.Right; }
                if (other.Left >= orig.Right && other.Left < limitR) { limitR = other.Left; }
            }
        }

        byte* basePtr = (byte*)bmp.GetPixels();
        int stride = bmp.RowBytes;
        const float colorTol = 26f;

        bool ColumnMatchesBg(int x, int y0, int y1)
        {
            if (!tilted)
            {
                if (x < 0 || x >= imgW) return false;
                y0 = Math.Clamp(y0, 0, imgH - 1);
                y1 = Math.Clamp(y1, y0 + 1, imgH);
                int total = 0, match = 0;
                int stepY = Math.Max(1, (y1 - y0) / 10);
                for (int y = y0; y < y1; y += stepY)
                {
                    byte* row = basePtr + (long)y * stride;
                    int px = x * 4;
                    float db = row[px + 0] - bgB, dg = row[px + 1] - bgG, dr = row[px + 2] - bgR;
                    total++;
                    if (MathF.Sqrt(dr * dr + dg * dg + db * db) <= colorTol) match++;
                }
                return total > 0 && match >= total * 0.72f;
            }
            else
            {
                int total = 0, match = 0;
                int stepY = Math.Max(1, (y1 - y0) / 10);
                float dx = x - pivotX;
                for (int y = y0; y < y1; y += stepY)
                {
                    float dy = y - pivotY;
                    int rx = (int)MathF.Round(pivotX + dx * cos - dy * sin);
                    int ry = (int)MathF.Round(pivotY + dx * sin + dy * cos);
                    if (rx < 0 || rx >= imgW || ry < 0 || ry >= imgH) return false;
                    byte* row = basePtr + (long)ry * stride;
                    int px = rx * 4;
                    float db = row[px + 0] - bgB, dg = row[px + 1] - bgG, dr = row[px + 2] - bgR;
                    total++;
                    if (MathF.Sqrt(dr * dr + dg * dg + db * db) <= colorTol) match++;
                }
                return total > 0 && match >= total * 0.72f;
            }
        }

        int oy0 = (int)MathF.Floor(orig.Top);
        int oy1 = (int)MathF.Ceiling(orig.Bottom);
        int ox0 = (int)MathF.Floor(orig.Left);
        int ox1 = (int)MathF.Ceiling(orig.Right);

        int distL = 0; bool hitVisualL = false;
        int capL = Math.Max(0, ox0 - (int)MathF.Ceiling(limitL));
        for (int d = 1; d <= capL; d++)
        {
            if (!ColumnMatchesBg(ox0 - d, oy0, oy1)) { hitVisualL = true; break; }
            distL = d;
        }

        int distR = 0; bool hitVisualR = false;
        int capR = Math.Max(0, (int)MathF.Floor(limitR) - ox1);
        for (int d = 1; d <= capR; d++)
        {
            if (!ColumnMatchesBg(ox1 + d - 1, oy0, oy1)) { hitVisualR = true; break; }
            distR = d;
        }

        // 仅当左右两侧均检测到真实视觉容器边界（按钮/胶囊/徽章）时才对称居中，防止左栏标题因碰画布边与邻栏被误居中
        if (hitVisualL && hitVisualR && MathF.Abs(distL - distR) <= MathF.Max(14f, orig.Height * 0.70f))
            return TextAlign.Center;

        // 2. 整图水平居中大标题（仅水平块启用，避免误将倾斜左对齐卡片标题居中）
        if (!tilted)
        {
            float origCenter = (orig.Left + orig.Right) * 0.5f;
            if (orig.Width < imgW * 0.75f && MathF.Abs(origCenter - imgW * 0.5f) < imgW * 0.10f && orig.Height >= 28f)
                return TextAlign.Center;
        }

        // 3. 默认左对齐（UI 侧栏菜单、卡片标题、描述均严格锚定 Left）
        return TextAlign.Left;
    }

    private static (RectangleF Bounds, RectangleF[] LineRects) DrawHorizontalBlock(SKCanvas canvas, SKTypeface typeface, string text, RectangleF box,
        TextAlign alignment, TextBlockStyle style, SKColor bgMean, float bgStd, float minFont, float maxFont, int sourceLineCount)
    {
        using var font = new SKFont(typeface, maxFont) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using var measurePaint = new SKPaint(font) { IsAntialias = true };

        bool isMultiLinePara = sourceLineCount >= 3 && alignment == TextAlign.Left;
        float lineFactor = isMultiLinePara ? 1.26f : LineHeightFactor;

        float padX = alignment == TextAlign.Left ? 0f : MathF.Min(2f, box.Width * 0.03f);
        float maxW = MathF.Max(4f, box.Width - padX * 2f);
        float maxH = MathF.Max(4f, box.Height);

        // 二分搜索最大可容纳字号
        float bestSize = minFont;
        List<string> bestLines = WrapLines(text, maxW, measurePaint);
        bool foundFit = false;

        float lo = MathF.Min(6.5f, maxFont);
        float hi = maxFont;
        float actualWeight = typeface.FontStyle.Weight;
        int reqWeight = style.FontWeight > 0 ? style.FontWeight : (style.IsBold ? 700 : 400);
        for (int pass = 0; pass < 10; pass++)
        {
            float mid = (lo + hi) * 0.5f;
            font.Size = mid;
            measurePaint.TextSize = mid;
            var wrapped = WrapLines(text, maxW, measurePaint);
            float totalH = wrapped.Count == 1 ? mid * 0.96f : wrapped.Count * mid * lineFactor;
            float fauxPad = ComputeFauxBoldWidth(mid, reqWeight, (int)actualWeight);
            bool allWidthFit = true;
            foreach (var ln in wrapped)
            {
                if (measurePaint.MeasureText(ln) + fauxPad > maxW + 1.5f) { allWidthFit = false; break; }
            }
            if (totalH <= maxH + 2f && allWidthFit)
            {
                foundFit = true;
                bestSize = mid;
                bestLines = wrapped;
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        if (!foundFit)
        {
            bestSize = MathF.Max(6.5f, lo);
            font.Size = bestSize;
            measurePaint.TextSize = bestSize;
            bestLines = WrapLines(text, maxW, measurePaint);
        }

        // 优化 2 行 CJK 短大标题头重脚轻拆词（如 "技能提升教 / 科书" → "技能提升 / 教科书"）
        if (bestLines.Count == 2 && sourceLineCount == 2 && bestSize >= 24f
            && !text.Contains('\n') && text.Length is >= 4 and <= 16
            && bestLines[0].Length >= bestLines[1].Length * 2)
        {
            int split = -1;
            int midIdx = (text.Length + 1) / 2;
            int bestDist = int.MaxValue;
            for (int k = 1; k < text.Length; k++)
            {
                if (text[k] is ' ' or '\u3000' or '、')
                {
                    int d = Math.Abs(k - midIdx);
                    if (d < bestDist && d <= 3)
                    {
                        bestDist = d;
                        split = k;
                    }
                }
            }
            string firstHalf, secondHalf;
            if (split > 0)
            {
                firstHalf = text.Substring(0, split).TrimEnd();
                secondHalf = text.Substring(split + 1).TrimStart();
            }
            else
            {
                split = midIdx;
                while (split < text.Length - 1 && IsClosingPunct(text[split]))
                    split++;
                firstHalf = text.Substring(0, split).TrimEnd();
                secondHalf = text.Substring(split).TrimStart();
            }
            if (firstHalf.Length > 0 && secondHalf.Length > 0)
            {
                measurePaint.TextSize = bestSize;
                if (measurePaint.MeasureText(firstHalf) <= maxW + 1.5f
                    && measurePaint.MeasureText(secondHalf) <= maxW + 1.5f)
                {
                    bestLines = new List<string> { firstHalf, secondHalf };
                }
            }
        }

        font.Size = bestSize;
        var (fillPaint, strokePaint) = BuildPaints(font, bestSize, style, bgMean, bgStd);
        try
        {
            float lineH = bestLines.Count == 1 ? bestSize * 1.02f : bestSize * lineFactor;
            float totalH = bestLines.Count * lineH;
            // 多行左对齐印刷段落采用顶对齐；但若中文压缩为单行则垂直居中，避免撞到梯形/斜角顶部窄边
            bool topAlignPara = isMultiLinePara && bestLines.Count >= 2;
            float startY = topAlignPara ? box.Top : box.Top + (box.Height - totalH) * 0.5f;
            var fm = font.Metrics;
            float baselineOffset = (lineH - (fm.Descent - fm.Ascent)) * 0.5f - fm.Ascent;

            var lineRects = new RectangleF[bestLines.Count];
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = startY, maxY = startY + totalH;

            for (int li = 0; li < bestLines.Count; li++)
            {
                string line = bestLines[li];
                float tw = fillPaint.MeasureText(line);
                float x = alignment switch
                {
                    TextAlign.Center => box.Left + (box.Width - tw) * 0.5f,
                    TextAlign.Right => box.Right - padX - tw,
                    _ => box.Left + padX,
                };
                float lineTop = startY + li * lineH;
                float y = lineTop + baselineOffset;
                if (strokePaint != null)
                    canvas.DrawText(line, x, y, strokePaint);
                canvas.DrawText(line, x, y, fillPaint);

                float rw = MathF.Max(4f, tw);
                lineRects[li] = new RectangleF(x, lineTop, rw, lineH);
                if (x < minX) minX = x;
                if (x + rw > maxX) maxX = x + rw;
            }

            var actualBounds = bestLines.Count > 0 && maxX > minX
                ? RectangleF.FromLTRB(minX, minY, maxX, MathF.Max(minY + 4f, maxY))
                : box;
            return (actualBounds, lineRects.Length > 0 ? lineRects : new[] { actualBounds });
        }
        finally
        {
            fillPaint.Dispose();
            strokePaint?.Dispose();
        }
    }

    private static void DrawVerticalBlock(SKCanvas canvas, SKTypeface typeface, string text, RectangleF box,
        TextBlockStyle style, SKColor bgMean, float bgStd, float minFont, float maxFont)
    {
        using var font = new SKFont(typeface, maxFont) { Edging = SKFontEdging.Antialias, Subpixel = true };

        float lo = MathF.Max(9f, minFont * 0.85f);
        float hi = maxFont;
        float bestSize = lo;

        for (int pass = 0; pass < 9; pass++)
        {
            float mid = (lo + hi) * 0.5f;
            float charStep = mid * 1.08f;
            float colStep = mid * 1.25f;
            int rowsPerCol = Math.Max(1, (int)MathF.Floor(box.Height / charStep));
            int colsNeeded = (int)MathF.Ceiling((float)text.Length / rowsPerCol);
            if (colsNeeded * colStep <= box.Width + 2f)
            {
                bestSize = mid;
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        font.Size = bestSize;
        var (fillPaint, strokePaint) = BuildPaints(font, bestSize, style, bgMean, bgStd);
        try
        {
            float charStep = bestSize * 1.08f;
            float colStep = bestSize * 1.25f;
            int rowsPerCol = Math.Max(1, (int)MathF.Floor(box.Height / charStep));
            int colsNeeded = (int)MathF.Ceiling((float)text.Length / rowsPerCol);
            float totalW = colsNeeded * colStep;
            float startRight = box.Right - (box.Width - totalW) * 0.5f - colStep * 0.5f;
            float startTop = box.Top + MathF.Max(0f, (box.Height - Math.Min(rowsPerCol, text.Length) * charStep) * 0.5f);
            var fm = font.Metrics;
            float vCenterOffset = -(fm.Ascent + fm.Descent) * 0.5f;

            for (int idx = 0; idx < text.Length; idx++)
            {
                int col = idx / rowsPerCol;
                int row = idx % rowsPerCol;
                char ch = text[idx];
                string s = ch.ToString();
                float cx = startRight - col * colStep;
                float cy = startTop + row * charStep + charStep * 0.5f;

                if (ShouldRotateInVertical(ch))
                {
                    canvas.Save();
                    canvas.RotateDegrees(90f, cx, cy);
                    float w = fillPaint.MeasureText(s);
                    if (strokePaint != null)
                        canvas.DrawText(s, cx - w * 0.5f, cy + vCenterOffset, strokePaint);
                    canvas.DrawText(s, cx - w * 0.5f, cy + vCenterOffset, fillPaint);
                    canvas.Restore();
                }
                else
                {
                    float w = fillPaint.MeasureText(s);
                    if (strokePaint != null)
                        canvas.DrawText(s, cx - w * 0.5f, cy + vCenterOffset, strokePaint);
                    canvas.DrawText(s, cx - w * 0.5f, cy + vCenterOffset, fillPaint);
                }
            }
        }
        finally
        {
            fillPaint.Dispose();
            strokePaint?.Dispose();
        }
    }

    private static float ComputeFauxBoldWidth(float fontSize, int reqWeight, int actualWeight)
    {
        if (fontSize < 14f) return 0f;
        if (reqWeight >= 775 && actualWeight <= 720)
            return Math.Clamp(fontSize * 0.018f, 0.5f, 2.2f);
        if (reqWeight >= 550 && reqWeight <= 649 && actualWeight <= 450)
            return Math.Clamp(fontSize * 0.020f, 0.5f, 2.0f);
        return 0f;
    }

    private static (SKPaint Fill, SKPaint? Stroke) BuildPaints(SKFont font, float fontSize, TextBlockStyle style, SKColor bgMean, float bgStd)
    {
        int actualWeight = font.Typeface?.FontStyle.Weight ?? 400;
        int reqWeight = style.FontWeight > 0 ? style.FontWeight : (style.IsBold ? 700 : 400);
        float fauxBoldPx = ComputeFauxBoldWidth(fontSize, reqWeight, actualWeight);

        SKColor effectiveFill = style.FillColor;
        double bgLum = RelativeLuminance(bgMean);
        double contrast = WcagContrast(effectiveFill, bgMean);

        // 纯色深/浅 UI 底上若采样文字色过暗或过浅（对比度 < 4.2），温和提亮/压暗至可读阈值，不加突兀描边光晕
        if (!style.HasStroke && bgStd <= 38f && contrast < 4.2)
        {
            if (bgLum < 0.12)
            {
                SKColor targetLight = new SKColor(210, 210, 218);
                for (float t = 0.2f; t <= 0.851f; t += 0.13f)
                {
                    var cand = new SKColor(
                        (byte)Math.Round(style.FillColor.Red + (targetLight.Red - style.FillColor.Red) * t),
                        (byte)Math.Round(style.FillColor.Green + (targetLight.Green - style.FillColor.Green) * t),
                        (byte)Math.Round(style.FillColor.Blue + (targetLight.Blue - style.FillColor.Blue) * t));
                    effectiveFill = cand;
                    contrast = WcagContrast(effectiveFill, bgMean);
                    if (contrast >= 4.5) break;
                }
            }
            else if (bgLum > 0.72)
            {
                SKColor targetDark = new SKColor(32, 32, 38);
                for (float t = 0.2f; t <= 0.851f; t += 0.13f)
                {
                    var cand = new SKColor(
                        (byte)Math.Round(style.FillColor.Red + (targetDark.Red - style.FillColor.Red) * t),
                        (byte)Math.Round(style.FillColor.Green + (targetDark.Green - style.FillColor.Green) * t),
                        (byte)Math.Round(style.FillColor.Blue + (targetDark.Blue - style.FillColor.Blue) * t));
                    effectiveFill = cand;
                    contrast = WcagContrast(effectiveFill, bgMean);
                    if (contrast >= 4.5) break;
                }
            }
        }

        var fill = new SKPaint(font)
        {
            IsAntialias = true,
            Style = fauxBoldPx > 0f ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill,
            StrokeWidth = fauxBoldPx,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            Color = effectiveFill,
        };

        if (style.HasStroke)
        {
            float sw = Math.Clamp(style.StrokeWidthPx * 2f, 2.5f, fontSize * 0.24f) + fauxBoldPx;
            var stroke = new SKPaint(font)
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = sw,
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round,
                Color = style.StrokeColor,
            };
            return (fill, stroke);
        }

        // 未检测到原描边时，仅在背景与文字对比明显不足或高方差复杂纹理上才加极克制的柔和描边；
        // 对普通深浅 UI/气泡/海报纯色卡片绝不加多余黑边。
        if (contrast < 2.8 || (bgStd > 45f && contrast < 5.5))
        {
            float fillLum = RelativeLuminance(effectiveFill);
            SKColor haloColor = fillLum >= 0.45f
                ? new SKColor(18, 18, 22, 175)
                : new SKColor(250, 250, 252, 175);
            float sw = Math.Clamp(fontSize * 0.08f, 1.0f, 2.4f) + fauxBoldPx;
            var stroke = new SKPaint(font)
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = sw,
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round,
                Color = haloColor,
            };
            return (fill, stroke);
        }

        return (fill, null);
    }

    private static List<string> WrapLines(string text, float maxWidth, SKPaint paint)
    {
        var result = new List<string>();
        var paragraphs = text.Replace("\r\n", "\n").Split('\n');

        foreach (var para in paragraphs)
        {
            string trimmed = para.Trim();
            if (trimmed.Length == 0) continue;

            if (paint.MeasureText(trimmed) <= maxWidth)
            {
                result.Add(trimmed);
                continue;
            }

            string current = "";
            int i = 0;
            while (i < trimmed.Length)
            {
                // 拉丁连续单词/数字尽量保持完整换行，并把行尾标点粘连在前一个词上避免标点孤立落行首
                int start = i;
                if (IsWordChar(trimmed[i]))
                {
                    while (i < trimmed.Length && IsWordChar(trimmed[i])) i++;
                }
                else
                {
                    i++;
                }
                while (i < trimmed.Length && IsClosingPunct(trimmed[i])) i++;
                string token = trimmed.Substring(start, i - start);
                string candidate = current + token;
                if (current.Length == 0 || paint.MeasureText(candidate) <= maxWidth)
                {
                    current = candidate;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(current))
                        result.Add(current.TrimEnd());
                    string t = token.TrimStart();
                    if (paint.MeasureText(t) <= maxWidth)
                    {
                        current = t;
                    }
                    else
                    {
                        // 超长单词强制按字符折行
                        current = "";
                        foreach (char ch in t)
                        {
                            string c2 = current + ch;
                            if (current.Length > 0 && paint.MeasureText(c2) > maxWidth)
                            {
                                result.Add(current);
                                current = ch.ToString();
                            }
                            else
                            {
                                current = c2;
                            }
                        }
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(current))
                result.Add(current.TrimEnd());
        }

        if (result.Count == 0 && text.Length > 0) result.Add(text);
        return result;
    }

    private static bool IsWordChar(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '\'' or '-' or '%' or '.';

    private static bool IsClosingPunct(char c)
        => c is '!' or '?' or '.' or ',' or ';' or ':' or ')' or ']'
           or '！' or '？' or '。' or '，' or '、' or '；' or '：' or '）' or '】' or '」' or '』' or '…';

    private static bool ShouldRotateInVertical(char c)
        => c is '—' or '–' or '-' or '…' or '（' or '）' or '(' or ')' or '[' or ']' or '【' or '】' or '「' or '」' or '『' or '』' or '～' or '~' or ':' or '：';

    private static unsafe RectangleF ComputeSmartBox(SKBitmap bmp, RectangleF orig, TextAlign align, float angleDeg,
        IReadOnlyList<GroupedTextBlock> all, int selfIdx, int imgW, int imgH)
    {
        bool tilted = MathF.Abs(angleDeg) >= OrientedGeometry.MinTiltAngleDeg;
        float pivotX = orig.Left + orig.Width * 0.5f;
        float pivotY = orig.Top + orig.Height * 0.5f;
        var (bgMean, _) = SampleBackgroundStats(bmp, orig, pivotX, pivotY, tilted ? angleDeg : 0f);
        float bgR = bgMean.Red, bgG = bgMean.Green, bgB = bgMean.Blue;

        int maxLeft = (int)MathF.Floor(MathF.Min(orig.Width * 0.22f, 36f));
        int maxRight = (int)MathF.Floor(MathF.Min(orig.Width * 0.22f, align == TextAlign.Left ? 48f : 36f));
        int maxTop = (int)MathF.Floor(MathF.Min(orig.Height * 0.14f, align == TextAlign.Center ? 10f : 12f));
        int maxBottom = maxTop;

        float leftCap = orig.Left >= 6f ? 6f : 0f;
        float rightCap = orig.Right <= imgW - 6f ? imgW - 6f : imgW;
        float limitLeft = tilted ? orig.Left - maxLeft : MathF.Max(leftCap, orig.Left - maxLeft);
        float limitRight = tilted ? orig.Right + maxRight : MathF.Min(rightCap, orig.Right + maxRight);
        float limitTop = tilted ? orig.Top - maxTop : MathF.Max(0f, orig.Top - maxTop);
        float limitBottom = tilted ? orig.Bottom + maxBottom : MathF.Min(imgH, orig.Bottom + maxBottom);

        for (int j = 0; j < all.Count; j++)
        {
            if (j == selfIdx) continue;
            RectangleF other;
            if (tilted)
            {
                var ob = all[j];
                float ocx = ob.Bounds.Left + ob.Bounds.Width * 0.5f;
                float ocy = ob.Bounds.Top + ob.Bounds.Height * 0.5f;
                float oAng = MathF.Abs(ob.AngleDeg) >= OrientedGeometry.MinTiltAngleDeg ? ob.AngleDeg : 0f;
                var oPoly = OrientedGeometry.RectToRotatedPolygon(ob.Bounds, ocx, ocy, oAng);
                var span = OrientedGeometry.ProjectToLocal(oPoly, ob.Bounds, pivotX, pivotY, angleDeg);
                other = RectangleF.FromLTRB(pivotX + span.MinU, pivotY + span.MinV, pivotX + span.MaxU, pivotY + span.MaxV);
            }
            else
            {
                other = all[j].Bounds;
            }
            if (other.Bottom > orig.Top && other.Top < orig.Bottom)
            {
                if (other.Right <= orig.Left) limitLeft = MathF.Max(limitLeft, other.Right + KeepOutPx);
                if (other.Left >= orig.Right) limitRight = MathF.Min(limitRight, other.Left - KeepOutPx);
            }
            if (other.Right > orig.Left && other.Left < orig.Right)
            {
                if (other.Bottom <= orig.Top) limitTop = MathF.Max(limitTop, other.Bottom + KeepOutPx);
                if (other.Top >= orig.Bottom) limitBottom = MathF.Min(limitBottom, other.Top - KeepOutPx);
            }
        }

        byte* basePtr = (byte*)bmp.GetPixels();
        int stride = bmp.RowBytes;
        const float colorTol = 30f;

        float cos = tilted ? MathF.Cos(angleDeg * (MathF.PI / 180f)) : 1f;
        float sin = tilted ? MathF.Sin(angleDeg * (MathF.PI / 180f)) : 0f;

        bool StripMatchesBg(int x0, int y0, int x1, int y1)
        {
            if (!tilted)
            {
                x0 = Math.Clamp(x0, 0, imgW - 1);
                y0 = Math.Clamp(y0, 0, imgH - 1);
                x1 = Math.Clamp(x1, x0 + 1, imgW);
                y1 = Math.Clamp(y1, y0 + 1, imgH);
                int total = 0, match = 0;
                int stepX = Math.Max(1, (x1 - x0) / 12);
                int stepY = Math.Max(1, (y1 - y0) / 12);
                bool isVerticalEdgeStrip = (x1 - x0) <= 2 && (y1 - y0) >= 12;
                int topEnd = y0 + (y1 - y0) / 3;
                int botStart = y1 - (y1 - y0) / 3;
                int topTotal = 0, topMatch = 0, botTotal = 0, botMatch = 0;
                for (int y = y0; y < y1; y += stepY)
                {
                    byte* row = basePtr + (long)y * stride;
                    for (int x = x0; x < x1; x += stepX)
                    {
                        int px = x * 4;
                        float db = row[px + 0] - bgB;
                        float dg = row[px + 1] - bgG;
                        float dr = row[px + 2] - bgR;
                        bool hit = MathF.Sqrt(dr * dr + dg * dg + db * db) <= colorTol;
                        total++;
                        if (hit) match++;
                        if (isVerticalEdgeStrip)
                        {
                            if (y < topEnd) { topTotal++; if (hit) topMatch++; }
                            else if (y >= botStart) { botTotal++; if (hit) botMatch++; }
                        }
                    }
                }
                if (isVerticalEdgeStrip)
                {
                    if (total == 0 || match < total * 0.88f) return false;
                    if (topTotal > 0 && topMatch < topTotal * 0.72f) return false;
                    if (botTotal > 0 && botMatch < botTotal * 0.72f) return false;
                    return true;
                }
                return total > 0 && match >= total * 0.72f;
            }
            else
            {
                int total = 0, match = 0;
                int stepX = Math.Max(1, (x1 - x0) / 12);
                int stepY = Math.Max(1, (y1 - y0) / 12);
                for (int y = y0; y < y1; y += stepY)
                {
                    float dy = y - pivotY;
                    for (int x = x0; x < x1; x += stepX)
                    {
                        float dx = x - pivotX;
                        int rx = (int)MathF.Round(pivotX + dx * cos - dy * sin);
                        int ry = (int)MathF.Round(pivotY + dx * sin + dy * cos);
                        if (rx < 0 || rx >= imgW || ry < 0 || ry >= imgH) return false;
                        byte* row = basePtr + (long)ry * stride;
                        int px = rx * 4;
                        float db = row[px + 0] - bgB;
                        float dg = row[px + 1] - bgG;
                        float dr = row[px + 2] - bgR;
                        total++;
                        if (MathF.Sqrt(dr * dr + dg * dg + db * db) <= colorTol) match++;
                    }
                }
                return total > 0 && match >= total * 0.72f;
            }
        }

        int oy0 = (int)MathF.Floor(orig.Top);
        int oy1 = (int)MathF.Ceiling(orig.Bottom);
        int ox0 = (int)MathF.Floor(orig.Left);
        int ox1 = (int)MathF.Ceiling(orig.Right);

        int availL = 0;
        if (align != TextAlign.Left)
        {
            int capL = Math.Max(0, ox0 - (int)MathF.Ceiling(limitLeft));
            for (int d = 1; d <= capL; d++)
            {
                if (!StripMatchesBg(ox0 - d, oy0, ox0 - d + 1, oy1)) break;
                availL = d;
            }
        }

        int availR = 0;
        if (align != TextAlign.Right)
        {
            int capR = Math.Max(0, (int)MathF.Floor(limitRight) - ox1);
            for (int d = 1; d <= capR; d++)
            {
                if (!StripMatchesBg(ox1 + d - 1, oy0, ox1 + d, oy1)) break;
                availR = d;
            }
        }

        int availT = 0;
        int capT = Math.Max(0, oy0 - (int)MathF.Ceiling(limitTop));
        for (int d = 1; d <= capT; d++)
        {
            if (!StripMatchesBg(ox0, oy0 - d, ox1, oy0 - d + 1)) break;
            availT = d;
        }

        int availB = 0;
        int capB = Math.Max(0, (int)MathF.Floor(limitBottom) - oy1);
        for (int d = 1; d <= capB; d++)
        {
            if (!StripMatchesBg(ox0, oy1 + d - 1, ox1, oy1 + d)) break;
            availB = d;
        }

        // 锚定约束：左对齐绝不左移，右对齐绝不右移，居中严格对称扩展
        float left, right;
        if (align == TextAlign.Left)
        {
            left = orig.Left;
            right = orig.Right + availR;
        }
        else if (align == TextAlign.Right)
        {
            left = orig.Left - availL;
            right = orig.Right;
        }
        else
        {
            int sym = Math.Min(availL, availR);
            left = orig.Left - sym;
            right = orig.Right + sym;
        }

        int symV = Math.Min(availT, availB);
        float top = orig.Top - symV;
        float bottom = orig.Bottom + symV;
        return RectangleF.FromLTRB(left, top, right, bottom);
    }

    private static unsafe (SKColor Mean, float StdDev) SampleBackgroundStats(
        SKBitmap bmp, RectangleF box, float pivotX = 0f, float pivotY = 0f, float angleDeg = 0f)
    {
        bool tilted = MathF.Abs(angleDeg) >= OrientedGeometry.MinTiltAngleDeg;
        var rs = new List<int>(256);
        var gs = new List<int>(256);
        var bs = new List<int>(256);
        var lums = new List<float>(256);

        byte* basePtr = (byte*)bmp.GetPixels();
        int stride = bmp.RowBytes;
        if (!tilted)
        {
            int x0 = Math.Clamp((int)MathF.Floor(box.Left), 0, bmp.Width - 1);
            int y0 = Math.Clamp((int)MathF.Floor(box.Top), 0, bmp.Height - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(box.Right), x0 + 1, bmp.Width);
            int y1 = Math.Clamp((int)MathF.Ceiling(box.Bottom), y0 + 1, bmp.Height);
            int stepX = Math.Max(1, (x1 - x0) / 16);
            int stepY = Math.Max(1, (y1 - y0) / 16);
            for (int y = y0; y < y1; y += stepY)
            {
                byte* row = basePtr + (long)y * stride;
                for (int x = x0; x < x1; x += stepX)
                {
                    int px = x * 4;
                    byte b = row[px + 0], g = row[px + 1], r = row[px + 2];
                    rs.Add(r); gs.Add(g); bs.Add(b);
                    lums.Add(0.299f * r + 0.587f * g + 0.114f * b);
                }
            }
        }
        else
        {
            float rad = angleDeg * (MathF.PI / 180f);
            float cos = MathF.Cos(rad), sin = MathF.Sin(rad);
            int x0 = (int)MathF.Floor(box.Left), x1 = (int)MathF.Ceiling(box.Right);
            int y0 = (int)MathF.Floor(box.Top), y1 = (int)MathF.Ceiling(box.Bottom);
            int stepX = Math.Max(1, (x1 - x0) / 16);
            int stepY = Math.Max(1, (y1 - y0) / 16);
            for (int y = y0; y < y1; y += stepY)
            {
                float dy = y - pivotY;
                for (int x = x0; x < x1; x += stepX)
                {
                    float dx = x - pivotX;
                    int rx = (int)MathF.Round(pivotX + dx * cos - dy * sin);
                    int ry = (int)MathF.Round(pivotY + dx * sin + dy * cos);
                    if (rx < 0 || rx >= bmp.Width || ry < 0 || ry >= bmp.Height) continue;
                    byte* row = basePtr + (long)ry * stride;
                    int px = rx * 4;
                    byte b = row[px + 0], g = row[px + 1], r = row[px + 2];
                    rs.Add(r); gs.Add(g); bs.Add(b);
                    lums.Add(0.299f * r + 0.587f * g + 0.114f * b);
                }
            }
        }
        if (lums.Count == 0) return (SKColors.White, 0f);
        rs.Sort(); gs.Sort(); bs.Sort(); lums.Sort();
        int n = lums.Count;
        int lo = Math.Clamp((int)(n * 0.10f), 0, n - 1);
        int hi = Math.Clamp(Math.Max(lo + 1, (int)(n * 0.90f)), lo + 1, n);
        double sLum = 0, sLum2 = 0;
        for (int i = lo; i < hi; i++)
        {
            sLum += lums[i];
            sLum2 += lums[i] * lums[i];
        }
        int cnt = hi - lo;
        double meanLum = sLum / cnt;
        float std = MathF.Sqrt(MathF.Max(0f, (float)(sLum2 / cnt - meanLum * meanLum)));
        var meanColor = new SKColor((byte)rs[n / 2], (byte)gs[n / 2], (byte)bs[n / 2]);
        return (meanColor, std);
    }

    private static float RelativeLuminance(SKColor c)
    {
        static float Chan(byte v)
        {
            float s = v / 255f;
            return s <= 0.03928f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return 0.2126f * Chan(c.Red) + 0.7152f * Chan(c.Green) + 0.0722f * Chan(c.Blue);
    }

    private static double WcagContrast(SKColor a, SKColor b)
    {
        float la = RelativeLuminance(a);
        float lb = RelativeLuminance(b);
        float l1 = MathF.Max(la, lb), l2 = MathF.Min(la, lb);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    private static SKTypeface ResolveTypeface(string targetLanguage, int fontWeight, string text)
    {
#if MACOS
        // Microsoft YaHei / Segoe UI / Yu Gothic are Windows-only. If none of them match, Skia
        // silently falls back to the default Latin face and draws CJK as tofu boxes, so use the
        // real macOS system fonts and verify glyph coverage against the translated text.
        string[] candidates = targetLanguage switch
        {
            "zh" => new[] { "PingFang SC", "Hiragino Sans GB", "Heiti SC", "Songti SC", "STHeiti" },
            "cht" => new[] { "PingFang TC", "PingFang HK", "Heiti TC", "Songti TC", "PingFang SC" },
            "ja" => new[] { "Hiragino Sans", "Hiragino Sans GB", "Hiragino Maru Gothic ProN", "Toppan Bunkyu Gothic" },
            "ko" => new[] { "Apple SD Gothic Neo", "AppleGothic" },
            "ru" or "uk" or "bg" or "sr" => new[] { "Helvetica Neue", "Arial", "PingFang SC" },
            "ar" or "he" or "fa" or "ur" => new[] { "Geeza Pro", "Helvetica Neue", "Arial", "PingFang SC" },
            "th" => new[] { "Thonburi", "Ayuthaya", "Helvetica Neue", "PingFang SC" },
            _ => new[] { "Helvetica Neue", "PingFang SC", "Arial" }
        };
#else
        string[] candidates = targetLanguage switch
        {
            "ja" => new[] { "Yu Gothic UI", "Yu Gothic", "Meiryo", "Microsoft YaHei UI" },
            "ko" => new[] { "Malgun Gothic", "Microsoft YaHei UI" },
            "ru" or "uk" or "bg" or "sr" => new[] { "Segoe UI", "Arial" },
            "ar" or "he" or "fa" or "ur" => new[] { "Segoe UI", "Tahoma" },
            "th" => new[] { "Leelawadee UI", "Tahoma" },
            _ => new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI" }
        };
#endif
        var weight = fontWeight switch
        {
            <= 350 => SKFontStyleWeight.Light,
            <= 549 => SKFontStyleWeight.Normal,
            <= 649 => SKFontStyleWeight.SemiBold,
            <= 750 => SKFontStyleWeight.Bold,
            _ => SKFontStyleWeight.ExtraBold,
        };
        var style = new SKFontStyle(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        int required = CountRenderableGlyphs(text);
        SKTypeface? best = null;
        int bestCovered = -1;
        foreach (var name in candidates)
        {
            var tf = SKTypeface.FromFamilyName(name, style);
            if (tf == null) continue;
            if (!string.Equals(tf.FamilyName, name, StringComparison.OrdinalIgnoreCase))
            {
                tf.Dispose();
                continue;
            }
            int covered = CountCoveredGlyphs(tf, text);
            if (covered >= required) return tf;
            if (covered > bestCovered)
            {
                best?.Dispose();
                best = tf;
                bestCovered = covered;
            }
            else
            {
                tf.Dispose();
            }
        }
        if (best != null) return best;
        return SKTypeface.FromFamilyName(candidates[0], style) ?? SKTypeface.Default;
    }

    private static int CountRenderableGlyphs(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                count++;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c) || char.IsControl(c) || char.IsLowSurrogate(c)) continue;
            count++;
        }
        return count;
    }

    private static int CountCoveredGlyphs(SKTypeface typeface, string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int codepoint;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                codepoint = char.ConvertToUtf32(c, text[i + 1]);
                i++;
            }
            else
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c) || char.IsLowSurrogate(c)) continue;
                codepoint = c;
            }
            if (typeface.GetGlyph(codepoint) != 0) count++;
        }
        return count;
    }
}
