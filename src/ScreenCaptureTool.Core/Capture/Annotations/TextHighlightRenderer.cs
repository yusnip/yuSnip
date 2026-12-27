using System;
using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;

namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>
/// OCR 文字高亮渲染器：
/// - 支持右手 \ 方向 8° 斜头矩形（Chisel）、纯直角矩形（Rect）、圆形胶囊（Round）；
/// - 使用 stackalloc 256 桶直方图 O(N) 零分配估计局部背景 B 与前景文字芯色 F；
/// - 使用 ArrayPool 池化临时缓冲，消除 GC 尖峰；
/// - 去残边 / 去 ClearType 毛边：多通道感知覆墨度 wLuma + 轴向盒与单调性区分 ClearType vs 真彩色图标 +
///   剥离原字重建纯净底色 cleanBg 再合成自定义文字色；
/// - 导出（<see cref="Composite"/>）与预览（<see cref="RenderPatchPixels"/> / <see cref="BuildPatch"/>）
///   共享同一套计算内核，保证字节级一致。
/// </summary>
public static class TextHighlightRenderer
{
    private const float AntialiasPadPx = 0.5f;
    private const float RingStdThreshold = 35.0f;
    private const int MinContrastSamples = 12;
    private const float MinColorContrast = 18.0f;
    private const float InkNoiseFloor = 0.025f;
    private const float InkStretchRange = 0.90f;
    private const float AxisBoxTolerance = 18.0f;
    private const float MinChannelDelta = 20.0f;
    private const float PerpColorGuardStart = 60.0f;
    private const float PerpColorGuardSpan = 55.0f;
    private const float ClearTypeSatBonus = 95.0f;
    private const float PureBgStdThreshold = 24.0f;
    private const int SamplePadPx = 4;

    /// <summary>单个文字高亮条带在横向所需的支撑外扩余量（物理像素）。</summary>
    public static float GetRunSupportPaddingX(float height, HighlighterTipShape tipShape)
    {
        float h = Math.Max(1.0f, height);
        return tipShape switch
        {
            HighlighterTipShape.Chisel => h * BrushRasterizer.ChiselTan + AntialiasPadPx + 1.0f,
            HighlighterTipShape.Rect => AntialiasPadPx + 1.5f,
            _ => h * 0.5f + AntialiasPadPx + 1.0f,
        };
    }

    /// <summary>单个文字高亮条带在纵向所需的抗锯齿外扩余量（物理像素，扩至 2.0 防截断 ClearType 与上下升降部）。</summary>
    public static float GetRunSupportPaddingY() => 2.0f;

    /// <summary>
    /// 构造单个高亮条带的几何表示：
    /// - 倾斜文字行（|SkewAngleDeg| > 3°且有 4 点多边形）：返回沿行轴向微扩的旋转多边形；
    /// - 水平 Chisel 条带：右手 \ 方向 8° 平行四边形（顶边偏左、底边偏右，不切首尾笔画）；
    /// - 水平 Rect 条带：0° 纯直角矩形；
    /// - 水平 Round 条带：返回基础矩形并置 <paramref name="isRoundCapsule"/> = true。
    /// </summary>
    public static PointF[] GetRunPolygon(TextHighlightRun run, HighlighterTipShape tipShape, out bool isRoundCapsule)
    {
        if (run.Polygon is { Length: >= 4 } poly && MathF.Abs(run.SkewAngleDeg) > 3.0f)
        {
            isRoundCapsule = false;
            float h = Math.Max(1.0f, Dist(poly[0], poly[3]));
            float pad = tipShape switch
            {
                HighlighterTipShape.Chisel => h * 0.5f * BrushRasterizer.ChiselTan,
                HighlighterTipShape.Rect => 1.0f,
                _ => h * 0.25f,
            };

            float ux = poly[1].X - poly[0].X;
            float uy = poly[1].Y - poly[0].Y;
            float len = MathF.Sqrt(ux * ux + uy * uy);
            if (len > 1e-4f)
            {
                ux /= len;
                uy /= len;
                return new[]
                {
                    new PointF(poly[0].X - ux * pad, poly[0].Y - uy * pad),
                    new PointF(poly[1].X + ux * pad, poly[1].Y + uy * pad),
                    new PointF(poly[2].X + ux * pad, poly[2].Y + uy * pad),
                    new PointF(poly[3].X - ux * pad, poly[3].Y - uy * pad),
                };
            }
            return (PointF[])poly.Clone();
        }

        RectangleF r = run.GetBaseBounds();
        if (tipShape == HighlighterTipShape.Round)
        {
            isRoundCapsule = true;
            return new[]
            {
                new PointF(r.Left, r.Top),
                new PointF(r.Right, r.Top),
                new PointF(r.Right, r.Bottom),
                new PointF(r.Left, r.Bottom),
            };
        }

        isRoundCapsule = false;
        if (tipShape == HighlighterTipShape.Rect)
        {
            return new[]
            {
                new PointF(r.Left, r.Top),
                new PointF(r.Right, r.Top),
                new PointF(r.Right, r.Bottom),
                new PointF(r.Left, r.Bottom),
            };
        }

        // 右手 \ 方向 8°：顶左 (-skewTotal) / 顶右 (0) / 底右 (+skewTotal) / 底左 (0)
        float skewTotal = Math.Max(1.0f, r.Height) * BrushRasterizer.ChiselTan;
        return new[]
        {
            new PointF(r.Left - skewTotal, r.Top),
            new PointF(r.Right, r.Top),
            new PointF(r.Right + skewTotal, r.Bottom),
            new PointF(r.Left, r.Bottom),
        };
    }

    /// <summary>计算局部预览补丁的物理像素屏幕矩形（供 Avalonia WriteableBitmap 分配尺寸）。</summary>
    public static bool ComputePatchBounds(
        Rectangle sourceScreenRect, TextHighlightShape? shape, out Rectangle patchScreenRect)
    {
        patchScreenRect = Rectangle.Empty;
        if (shape == null || shape.Runs.Count == 0) return false;

        bool doFill = shape.HasHighlightFill && shape.HighlightOpacity > 0.0f && shape.HighlightColor.A > 0;
        bool doText = shape.TextColor.HasValue && shape.TextColor.Value.A > 0;
        if (!doFill && !doText) return false;

        RectangleF bounds = shape.Bounds;
        if (bounds.IsEmpty) return false;

        int clipL = Math.Max(sourceScreenRect.Left, (int)MathF.Floor(bounds.Left) - 1);
        int clipT = Math.Max(sourceScreenRect.Top, (int)MathF.Floor(bounds.Top) - 1);
        int clipR = Math.Min(sourceScreenRect.Right, (int)MathF.Ceiling(bounds.Right) + 1);
        int clipB = Math.Min(sourceScreenRect.Bottom, (int)MathF.Ceiling(bounds.Bottom) + 1);
        if (clipL >= clipR || clipT >= clipB) return false;

        patchScreenRect = Rectangle.FromLTRB(clipL, clipT, clipR, clipB);
        return true;
    }

    /// <summary>
    /// 直接在目标位图缓冲（Windows 小端 BGRA）上合成文字高亮标注（导出路径）。
    /// </summary>
    public static unsafe void Composite(
        byte* dstScan0,
        int dstStride,
        int dstWidth,
        int dstHeight,
        int dstOriginX,
        int dstOriginY,
        TextHighlightShape shape,
        bool dstIsPremul = false)
    {
        if (dstScan0 == null || dstWidth <= 0 || dstHeight <= 0 || shape == null) return;
        if (shape.Runs.Count == 0) return;

        bool doFill = shape.HasHighlightFill && shape.HighlightOpacity > 0.0f && shape.HighlightColor.A > 0;
        bool doText = shape.TextColor.HasValue && shape.TextColor.Value.A > 0;
        if (!doFill && !doText) return;

        CompositeCore(dstScan0, dstStride, dstWidth, dstHeight, dstOriginX, dstOriginY, shape, dstIsPremul, null);
    }

    /// <summary>
    /// 直接将高亮补丁像素写入调用方锁定的 BGRA 缓冲（供 Avalonia WriteableBitmap 零 GDI+ 中转使用）。
    /// 未被荧光笔覆盖的像素保持全透明 (0,0,0,0)。
    /// </summary>
    public static unsafe bool RenderPatchPixels(
        byte* srcScan0,
        int srcStride,
        int srcWidth,
        int srcHeight,
        Rectangle sourceScreenRect,
        bool srcIsPremul,
        TextHighlightShape shape,
        byte* dstScan0,
        int dstStride,
        int dstWidth,
        int dstHeight,
        int dstOriginX,
        int dstOriginY,
        bool dstIsPremul = true)
    {
        if (srcScan0 == null || dstScan0 == null || srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
            return false;

        if (!ComputePatchBounds(sourceScreenRect, shape, out Rectangle patchRect))
            return false;

        int clipL = patchRect.Left;
        int clipT = patchRect.Top;
        int clipR = patchRect.Right;
        int clipB = patchRect.Bottom;

        int workL = Math.Max(sourceScreenRect.Left, clipL - SamplePadPx);
        int workT = Math.Max(sourceScreenRect.Top, clipT - SamplePadPx);
        int workR = Math.Min(sourceScreenRect.Right, clipR + SamplePadPx);
        int workB = Math.Min(sourceScreenRect.Bottom, clipB + SamplePadPx);
        int workW = workR - workL;
        int workH = workB - workT;
        if (workW <= 0 || workH <= 0) return false;

        int workStride = workW * 4;
        int workBytes = workStride * workH;
        int covBytes = workW * workH;

        byte[] workBuf = ArrayPool<byte>.Shared.Rent(workBytes);
        byte[] covMask = ArrayPool<byte>.Shared.Rent(covBytes);
        try
        {
            Array.Clear(covMask, 0, covBytes);

            int sx0 = workL - sourceScreenRect.Left;
            int sy0 = workT - sourceScreenRect.Top;
            if (sx0 < 0 || sy0 < 0 || sx0 + workW > srcWidth || sy0 + workH > srcHeight)
                return false;

            fixed (byte* pWork = workBuf)
            fixed (byte* pCov = covMask)
            {
                for (int y = 0; y < workH; y++)
                {
                    byte* sRow = srcScan0 + (long)(sy0 + y) * srcStride + (long)sx0 * 4;
                    byte* dRow = pWork + (long)y * workStride;
                    Buffer.MemoryCopy(sRow, dRow, workStride, workStride);
                }

                CompositeCore(pWork, workStride, workW, workH, workL, workT, shape, srcIsPremul, pCov);

                int ox = clipL - workL;
                int oy = clipT - workT;
                int dx0 = clipL - dstOriginX;
                int dy0 = clipT - dstOriginY;
                int copyW = Math.Min(patchRect.Width, dstWidth - dx0);
                int copyH = Math.Min(patchRect.Height, dstHeight - dy0);
                if (copyW <= 0 || copyH <= 0 || dx0 < 0 || dy0 < 0) return false;

                for (int y = 0; y < copyH; y++)
                {
                    byte* sRow = pWork + (long)(y + oy) * workStride + (long)ox * 4;
                    byte* cRow = pCov + (long)(y + oy) * workW + ox;
                    byte* dRow = dstScan0 + (long)(dy0 + y) * dstStride + (long)dx0 * 4;

                    for (int x = 0; x < copyW; x++)
                    {
                        if (cRow[x] == 0)
                        {
                            *(int*)(dRow + x * 4) = 0;
                        }
                        else if (srcIsPremul == dstIsPremul)
                        {
                            *(int*)(dRow + x * 4) = *(int*)(sRow + x * 4);
                        }
                        else
                        {
                            int si = x * 4;
                            int a = sRow[si + 3];
                            if (a == 255)
                            {
                                *(int*)(dRow + si) = *(int*)(sRow + si);
                            }
                            else if (a == 0)
                            {
                                *(int*)(dRow + si) = 0;
                            }
                            else if (dstIsPremul)
                            {
                                dRow[si] = (byte)((sRow[si] * a + 127) / 255);
                                dRow[si + 1] = (byte)((sRow[si + 1] * a + 127) / 255);
                                dRow[si + 2] = (byte)((sRow[si + 2] * a + 127) / 255);
                                dRow[si + 3] = (byte)a;
                            }
                            else
                            {
                                float inv = 255.0f / a;
                                dRow[si] = (byte)Math.Min(255, (int)(sRow[si] * inv + 0.5f));
                                dRow[si + 1] = (byte)Math.Min(255, (int)(sRow[si + 1] * inv + 0.5f));
                                dRow[si + 2] = (byte)Math.Min(255, (int)(sRow[si + 2] * inv + 0.5f));
                                dRow[si + 3] = (byte)a;
                            }
                        }
                    }
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workBuf);
            ArrayPool<byte>.Shared.Return(covMask);
        }
    }

    /// <summary>
    /// 从原图生成局部预乘 BGRA 补丁 GDI+ 位图（兼容既有调用与控制台像素验证）。
    /// 未被荧光笔覆盖的像素保持全透明 (0,0,0,0)。
    /// </summary>
    public static unsafe Bitmap? BuildPatch(
        Bitmap source,
        Rectangle sourceScreenRect,
        TextHighlightShape shape,
        out Point origin)
    {
        origin = Point.Empty;
        if (source == null || !ComputePatchBounds(sourceScreenRect, shape, out Rectangle patchRect))
            return null;

        bool srcIsPremul = source.PixelFormat == PixelFormat.Format32bppPArgb;
        Bitmap? temp = null;
        Bitmap readBmp = source;
        try
        {
            if (source.PixelFormat is not (PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb or PixelFormat.Format32bppRgb))
            {
                temp = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(temp))
                {
                    g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height));
                }
                readBmp = temp;
                srcIsPremul = false;
            }

            bool forceOpaque = readBmp.PixelFormat == PixelFormat.Format32bppRgb;
            int workL = Math.Max(sourceScreenRect.Left, patchRect.Left - SamplePadPx);
            int workT = Math.Max(sourceScreenRect.Top, patchRect.Top - SamplePadPx);
            int workR = Math.Min(sourceScreenRect.Right, patchRect.Right + SamplePadPx);
            int workB = Math.Min(sourceScreenRect.Bottom, patchRect.Bottom + SamplePadPx);
            int workW = workR - workL;
            int workH = workB - workT;
            if (workW <= 0 || workH <= 0) return null;

            int workStride = workW * 4;
            int workBytes = workStride * workH;
            byte[] srcBuf = ArrayPool<byte>.Shared.Rent(workBytes);
            try
            {
                Rectangle srcCopyRect = new(workL - sourceScreenRect.Left, workT - sourceScreenRect.Top, workW, workH);
                BitmapData srcData = readBmp.LockBits(srcCopyRect, ImageLockMode.ReadOnly, readBmp.PixelFormat);
                try
                {
                    fixed (byte* pSrcBuf = srcBuf)
                    {
                        byte* sBase = (byte*)srcData.Scan0;
                        for (int y = 0; y < workH; y++)
                        {
                            byte* sRow = sBase + (long)y * srcData.Stride;
                            byte* dRow = pSrcBuf + (long)y * workStride;
                            Buffer.MemoryCopy(sRow, dRow, workStride, workStride);
                            if (forceOpaque)
                            {
                                for (int x = 3; x < workStride; x += 4)
                                    dRow[x] = 255;
                            }
                        }

                        var patch = new Bitmap(patchRect.Width, patchRect.Height, PixelFormat.Format32bppPArgb);
                        BitmapData dstData = patch.LockBits(
                            new Rectangle(0, 0, patchRect.Width, patchRect.Height),
                            ImageLockMode.WriteOnly,
                            PixelFormat.Format32bppPArgb);
                        bool ok = false;
                        try
                        {
                            ok = RenderPatchPixels(
                                pSrcBuf, workStride, workW, workH,
                                new Rectangle(workL, workT, workW, workH),
                                srcIsPremul,
                                shape,
                                (byte*)dstData.Scan0, dstData.Stride, patchRect.Width, patchRect.Height,
                                patchRect.Left, patchRect.Top,
                                dstIsPremul: true);
                        }
                        finally
                        {
                            patch.UnlockBits(dstData);
                        }

                        if (!ok)
                        {
                            patch.Dispose();
                            return null;
                        }

                        origin = new Point(patchRect.Left, patchRect.Top);
                        return patch;
                    }
                }
                finally
                {
                    readBmp.UnlockBits(srcData);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(srcBuf);
            }
        }
        finally
        {
            temp?.Dispose();
        }
    }

    private readonly struct BgFgModel
    {
        public readonly bool Valid;
        public readonly float BgB, BgG, BgR;
        public readonly float FgB, FgG, FgR;
        public readonly float BgStd;
        public readonly float BgSat;
        public readonly float FgSat;
        public readonly float MinB, MaxB, MinG, MaxG, MinR, MaxR;
        public readonly float Vx, Vy, Vz;
        public readonly float InvLen2;

        public BgFgModel(
            float bgB, float bgG, float bgR,
            float fgB, float fgG, float fgR,
            float bgStd)
        {
            Valid = true;
            BgB = bgB; BgG = bgG; BgR = bgR;
            FgB = fgB; FgG = fgG; FgR = fgR;
            BgStd = bgStd;
            BgSat = MathF.Max(bgR, MathF.Max(bgG, bgB)) - MathF.Min(bgR, MathF.Min(bgG, bgB));
            FgSat = MathF.Max(fgR, MathF.Max(fgG, fgB)) - MathF.Min(fgR, MathF.Min(fgG, fgB));
            MinB = MathF.Min(bgB, fgB); MaxB = MathF.Max(bgB, fgB);
            MinG = MathF.Min(bgG, fgG); MaxG = MathF.Max(bgG, fgG);
            MinR = MathF.Min(bgR, fgR); MaxR = MathF.Max(bgR, fgR);
            Vx = fgB - bgB;
            Vy = fgG - bgG;
            Vz = fgR - bgR;
            float len2 = Vx * Vx + Vy * Vy + Vz * Vz;
            InvLen2 = len2 > 1e-6f ? 1.0f / len2 : 0.0f;
        }
    }

    private static unsafe void CompositeCore(
        byte* dstScan0,
        int dstStride,
        int dstWidth,
        int dstHeight,
        int dstOriginX,
        int dstOriginY,
        TextHighlightShape shape,
        bool dstIsPremul,
        byte* outCovMask)
    {
        RectangleF shapeBounds = shape.Bounds;
        if (shapeBounds.IsEmpty) return;

        int bx0 = Math.Max(0, (int)MathF.Floor(shapeBounds.Left - dstOriginX) - 1);
        int by0 = Math.Max(0, (int)MathF.Floor(shapeBounds.Top - dstOriginY) - 1);
        int bx1 = Math.Min(dstWidth - 1, (int)MathF.Ceiling(shapeBounds.Right - dstOriginX) + 1);
        int by1 = Math.Min(dstHeight - 1, (int)MathF.Ceiling(shapeBounds.Bottom - dstOriginY) + 1);
        if (bx0 > bx1 || by0 > by1) return;

        int bw = bx1 - bx0 + 1;
        int bh = by1 - by0 + 1;
        int pixelCount = bw * bh;

        bool doFill = shape.HasHighlightFill && shape.HighlightOpacity > 0.0f && shape.HighlightColor.A > 0;
        bool doText = shape.TextColor.HasValue && shape.TextColor.Value.A > 0;
        Color fillColor = shape.HighlightColor;
        int fillAlphaScale = doFill
            ? (int)(Math.Clamp(shape.HighlightOpacity * (fillColor.A / 255.0f), 0.0f, 1.0f) * 255.0f + 0.5f)
            : 0;
        if (fillAlphaScale <= 0) doFill = false;

        Color textColor = shape.TextColor ?? Color.Empty;
        float textAlphaNorm = doText ? textColor.A / 255.0f : 0.0f;

        byte[] mergedCov = ArrayPool<byte>.Shared.Rent(pixelCount);
        int[] runOwner = doText ? ArrayPool<int>.Shared.Rent(pixelCount) : Array.Empty<int>();
        BgFgModel[] runModels = doText ? new BgFgModel[shape.Runs.Count] : Array.Empty<BgFgModel>();

        try
        {
            Array.Clear(mergedCov, 0, pixelCount);
            if (doText) Array.Fill(runOwner, -1, 0, pixelCount);

            Span<float> hx = stackalloc float[16];
            Span<float> hy = stackalloc float[16];
            Span<float> ex = stackalloc float[16];
            Span<float> ey = stackalloc float[16];
            Span<float> nx = stackalloc float[16];
            Span<float> ny = stackalloc float[16];
            Span<float> invL2 = stackalloc float[16];

            // ── 步骤 A：逐条带算覆盖率 & O(N) 直方图估计各条带局部背景 B 与前景 F ──
            for (int ri = 0; ri < shape.Runs.Count; ri++)
            {
                TextHighlightRun run = shape.Runs[ri];
                RectangleF baseRect = run.GetBaseBounds();
                if (baseRect.Width <= 0.0f || baseRect.Height <= 0.0f) continue;

                PointF[] poly = GetRunPolygon(run, shape.TipShape, out bool isRoundCapsule);
                float padX = GetRunSupportPaddingX(baseRect.Height, shape.TipShape);
                float padY = GetRunSupportPaddingY();

                int rx0 = Math.Max(bx0, (int)MathF.Floor(baseRect.Left - padX - dstOriginX));
                int ry0 = Math.Max(by0, (int)MathF.Floor(baseRect.Top - padY - dstOriginY));
                int rx1 = Math.Min(bx1, (int)MathF.Ceiling(baseRect.Right + padX - dstOriginX));
                int ry1 = Math.Min(by1, (int)MathF.Ceiling(baseRect.Bottom + padY - dstOriginY));
                if (rx0 > rx1 || ry0 > ry1) continue;

                if (doText)
                {
                    runModels[ri] = EstimateBgFg(
                        dstScan0, dstStride, dstWidth, dstHeight, dstOriginX, dstOriginY, dstIsPremul,
                        baseRect);
                }

                if (isRoundCapsule)
                {
                    float radius = baseRect.Height * 0.5f;
                    float cy = baseRect.Top + radius - dstOriginY;
                    float lx = baseRect.Left - dstOriginX;
                    float rx = baseRect.Right - dstOriginX;
                    float reach = radius + AntialiasPadPx;

                    for (int y = ry0; y <= ry1; y++)
                    {
                        float fy = y + 0.5f;
                        float dy = fy - cy;
                        int rowOff = (y - by0) * bw;

                        for (int x = rx0; x <= rx1; x++)
                        {
                            float fx = x + 0.5f;
                            float cx = Math.Clamp(fx, lx, rx);
                            float dx = fx - cx;
                            float dist = MathF.Sqrt(dx * dx + dy * dy);
                            float edge = reach - dist;
                            if (edge <= 0.0f) continue;

                            byte cov = edge >= 1.0f ? (byte)255 : (byte)(edge * 255.0f + 0.5f);
                            int idx = rowOff + (x - bx0);
                            if (cov > mergedCov[idx])
                            {
                                mergedCov[idx] = cov;
                                if (doText) runOwner[idx] = ri;
                            }
                        }
                    }
                }
                else
                {
                    // 确保顺时针（Y 向下）以便外法向快筛精确无误
                    int count = Math.Min(poly.Length, 16);
                    for (int i = 0; i < count; i++)
                    {
                        hx[i] = poly[i].X - dstOriginX;
                        hy[i] = poly[i].Y - dstOriginY;
                    }

                    double signedArea2 = 0.0;
                    for (int i = 0; i < count; i++)
                    {
                        int j = i + 1 == count ? 0 : i + 1;
                        signedArea2 += (double)hx[i] * hy[j] - (double)hx[j] * hy[i];
                    }
                    if (signedArea2 < 0.0)
                    {
                        for (int l = 0, r_ = count - 1; l < r_; l++, r_--)
                        {
                            (hx[l], hx[r_]) = (hx[r_], hx[l]);
                            (hy[l], hy[r_]) = (hy[r_], hy[l]);
                        }
                    }

                    for (int i = 0; i < count; i++)
                    {
                        int j = i + 1 == count ? 0 : i + 1;
                        float dx = hx[j] - hx[i];
                        float dy = hy[j] - hy[i];
                        float l2 = dx * dx + dy * dy;
                        float len = MathF.Sqrt(l2);
                        ex[i] = dx;
                        ey[i] = dy;
                        invL2[i] = l2 > 1e-8f ? 1.0f / l2 : 0.0f;
                        float invLen = len > 1e-4f ? 1.0f / len : 0.0f;
                        nx[i] = dy * invLen;
                        ny[i] = -dx * invLen;
                    }

                    for (int y = ry0; y <= ry1; y++)
                    {
                        float fy = y + 0.5f;
                        int rowOff = (y - by0) * bw;

                        for (int x = rx0; x <= rx1; x++)
                        {
                            float fx = x + 0.5f;
                            bool outside = false;
                            bool hasNearOutside = false;
                            float maxSigned = float.MinValue;

                            for (int i = 0; i < count; i++)
                            {
                                float sd = (fx - hx[i]) * nx[i] + (fy - hy[i]) * ny[i];
                                if (sd >= AntialiasPadPx)
                                {
                                    outside = true;
                                    break;
                                }
                                if (sd > 0.0f) hasNearOutside = true;
                                if (sd > maxSigned) maxSigned = sd;
                            }
                            if (outside) continue;

                            byte cov;
                            if (maxSigned <= -AntialiasPadPx)
                            {
                                cov = 255;
                            }
                            else
                            {
                                float sdf;
                                if (!hasNearOutside)
                                {
                                    sdf = maxSigned;
                                }
                                else
                                {
                                    float d2 = float.MaxValue;
                                    for (int i = 0; i < count; i++)
                                    {
                                        float wx = fx - hx[i];
                                        float wy = fy - hy[i];
                                        float t = Math.Clamp((wx * ex[i] + wy * ey[i]) * invL2[i], 0.0f, 1.0f);
                                        float bx_ = wx - ex[i] * t;
                                        float by_ = wy - ey[i] * t;
                                        float dist2 = bx_ * bx_ + by_ * by_;
                                        if (dist2 < d2) d2 = dist2;
                                    }
                                    sdf = MathF.Sqrt(d2);
                                }
                                float alpha = AntialiasPadPx - sdf;
                                if (alpha <= 0.0f) continue;
                                cov = alpha >= 1.0f ? (byte)255 : (byte)(alpha * 255.0f + 0.5f);
                            }

                            int idx = rowOff + (x - bx0);
                            if (cov > mergedCov[idx])
                            {
                                mergedCov[idx] = cov;
                                if (doText) runOwner[idx] = ri;
                            }
                        }
                    }
                }
            }

            // 写回合并覆盖率（供 RenderPatchPixels 清零未被覆盖像素）
            if (outCovMask != null)
            {
                for (int y = by0; y <= by1; y++)
                {
                    byte* mRow = outCovMask + (long)y * dstWidth + bx0;
                    int rowOff = (y - by0) * bw;
                    for (int x = 0; x < bw; x++)
                        mRow[x] = mergedCov[rowOff + x];
                }
            }

            int srcB = fillColor.B;
            int srcG = fillColor.G;
            int srcR = fillColor.R;
            float csB = srcB * (1.0f / 255.0f);
            float csG = srcG * (1.0f / 255.0f);
            float csR = srcR * (1.0f / 255.0f);
            float tcB = textColor.B;
            float tcG = textColor.G;
            float tcR = textColor.R;

            // ── 步骤 B & C：Multiply 高亮底色 + 去残边/去 ClearType 毛边的独立文字改色 ──
            for (int y = by0; y <= by1; y++)
            {
                byte* dstRow = dstScan0 + (long)y * dstStride + (long)bx0 * 4;
                int rowOff = (y - by0) * bw;

                for (int x = 0; x < bw; x++)
                {
                    int idx = rowOff + x;
                    byte cov = mergedCov[idx];
                    if (cov == 0)
                    {
                        dstRow += 4;
                        continue;
                    }

                    int rawB = dstRow[0];
                    int rawG = dstRow[1];
                    int rawR = dstRow[2];
                    int rawA = dstRow[3];

                    float p0B = rawB;
                    float p0G = rawG;
                    float p0R = rawR;
                    if (dstIsPremul && rawA > 0 && rawA < 255)
                    {
                        float inv = 255.0f / rawA;
                        p0B = Math.Min(255.0f, rawB * inv);
                        p0G = Math.Min(255.0f, rawG * inv);
                        p0R = Math.Min(255.0f, rawR * inv);
                    }

                    int fillA = doFill ? (cov * fillAlphaScale + 127) / 255 : 0;

                    // 步骤 B：Multiply 高亮底色
                    if (fillA > 0)
                    {
                        if (rawA == 255)
                        {
                            int invA = 255 - fillA;
                            int mulB = (rawB * srcB + 127) / 255;
                            int mulG = (rawG * srcG + 127) / 255;
                            int mulR = (rawR * srcR + 127) / 255;

                            dstRow[0] = (byte)((mulB * fillA + rawB * invA + 127) / 255);
                            dstRow[1] = (byte)((mulG * fillA + rawG * invA + 127) / 255);
                            dstRow[2] = (byte)((mulR * fillA + rawR * invA + 127) / 255);
                            dstRow[3] = 255;
                        }
                        else if (rawA == 0)
                        {
                            if (dstIsPremul)
                            {
                                dstRow[0] = (byte)((srcB * fillA + 127) / 255);
                                dstRow[1] = (byte)((srcG * fillA + 127) / 255);
                                dstRow[2] = (byte)((srcR * fillA + 127) / 255);
                            }
                            else
                            {
                                dstRow[0] = (byte)srcB;
                                dstRow[1] = (byte)srcG;
                                dstRow[2] = (byte)srcR;
                            }
                            dstRow[3] = (byte)fillA;
                        }
                        else
                        {
                            float as_ = fillA * (1.0f / 255.0f);
                            float ad = rawA * (1.0f / 255.0f);
                            float invAs = 1.0f - as_;
                            float invAd = 1.0f - ad;
                            float ao = as_ + ad - as_ * ad;

                            float srB = csB * as_;
                            float srG = csG * as_;
                            float srR = csR * as_;

                            float drB, drG, drR;
                            if (dstIsPremul)
                            {
                                drB = rawB * (1.0f / 255.0f);
                                drG = rawG * (1.0f / 255.0f);
                                drR = rawR * (1.0f / 255.0f);
                            }
                            else
                            {
                                float dScale = ad * (1.0f / 255.0f);
                                drB = rawB * dScale;
                                drG = rawG * dScale;
                                drR = rawR * dScale;
                            }

                            float outBp = srB * invAd + drB * invAs + srB * drB;
                            float outGp = srG * invAd + drG * invAs + srG * drG;
                            float outRp = srR * invAd + drR * invAs + srR * drR;

                            byte outA = (byte)Math.Clamp((int)(ao * 255.0f + 0.5f), 0, 255);
                            if (dstIsPremul)
                            {
                                dstRow[0] = (byte)Math.Clamp((int)(outBp * 255.0f + 0.5f), 0, outA);
                                dstRow[1] = (byte)Math.Clamp((int)(outGp * 255.0f + 0.5f), 0, outA);
                                dstRow[2] = (byte)Math.Clamp((int)(outRp * 255.0f + 0.5f), 0, outA);
                            }
                            else
                            {
                                float invAo = ao > 0.0f ? (255.0f / ao) : 0.0f;
                                dstRow[0] = (byte)Math.Clamp((int)(outBp * invAo + 0.5f), 0, 255);
                                dstRow[1] = (byte)Math.Clamp((int)(outGp * invAo + 0.5f), 0, 255);
                                dstRow[2] = (byte)Math.Clamp((int)(outRp * invAo + 0.5f), 0, 255);
                            }
                            dstRow[3] = outA;
                        }
                    }

                    // 步骤 C：独立文字改色（剥离原字重建纯净底色 cleanBg，彻底消除黑/白残边与 ClearType 毛边）
                    if (doText && rawA > 0)
                    {
                        int ri = runOwner[idx];
                        if (ri >= 0 && runModels[ri].Valid)
                        {
                            BgFgModel m = runModels[ri];
                            float db = p0B - m.BgB;
                            float dg = p0G - m.BgG;
                            float dr = p0R - m.BgR;

                            float wProj = Math.Clamp((db * m.Vx + dg * m.Vy + dr * m.Vz) * m.InvLen2, 0.0f, 1.0f);

                            // 多通道感知覆盖率 wLuma（同时记录单通道最大覆盖率 maxChannelW 识别 ClearType 极浅彩边）
                            float lumaSum = 0.0f;
                            float lumaWeight = 0.0f;
                            float maxChannelW = 0.0f;
                            if (MathF.Abs(m.Vx) >= MinChannelDelta)
                            {
                                float wb = Math.Clamp(db / m.Vx, 0.0f, 1.0f);
                                lumaSum += wb * 0.114f;
                                lumaWeight += 0.114f;
                                if (wb > maxChannelW) maxChannelW = wb;
                            }
                            if (MathF.Abs(m.Vy) >= MinChannelDelta)
                            {
                                float wg = Math.Clamp(dg / m.Vy, 0.0f, 1.0f);
                                lumaSum += wg * 0.587f;
                                lumaWeight += 0.587f;
                                if (wg > maxChannelW) maxChannelW = wg;
                            }
                            if (MathF.Abs(m.Vz) >= MinChannelDelta)
                            {
                                float wr = Math.Clamp(dr / m.Vz, 0.0f, 1.0f);
                                lumaSum += wr * 0.299f;
                                lumaWeight += 0.299f;
                                if (wr > maxChannelW) maxChannelW = wr;
                            }
                            bool hasValidLuma = lumaWeight > 0.0f;
                            float wLuma = hasValidLuma ? (lumaSum / lumaWeight) : wProj;

                            // 轴向盒 + 饱和度硬上限 + 单调性区分 ClearType 亚像素边缘 vs 真彩色图标
                            bool inAxisBox =
                                p0B >= m.MinB - AxisBoxTolerance && p0B <= m.MaxB + AxisBoxTolerance &&
                                p0G >= m.MinG - AxisBoxTolerance && p0G <= m.MaxG + AxisBoxTolerance &&
                                p0R >= m.MinR - AxisBoxTolerance && p0R <= m.MaxR + AxisBoxTolerance;

                            float maxC = MathF.Max(p0R, MathF.Max(p0G, p0B));
                            float minC = MathF.Min(p0R, MathF.Min(p0G, p0B));
                            float sat = maxC - minC;
                            float maxSatBF = MathF.Max(m.BgSat, m.FgSat);
                            bool isMono = (p0R >= p0G && p0G >= p0B) || (p0B >= p0G && p0G >= p0R);

                            float pb = db - wProj * m.Vx;
                            float pg = dg - wProj * m.Vy;
                            float pr = dr - wProj * m.Vz;
                            float perpDist = MathF.Sqrt(pb * pb + pg * pg + pr * pr);

                            // 对称斜坡判据：精准区分 ClearType 亚像素橙/青彩边（如 (191,116,0)）与真彩色图标（如 #FF0000/#CC0000/#FF8000）
                            float midRB = (p0R + p0B) * 0.5f;
                            bool isClearTypeRamp = isMono && MathF.Abs(p0G - midRB) <= sat * 0.20f + 15.0f;
                            bool isClearTypeSafe = inAxisBox
                                && (sat <= maxSatBF + 125.0f || (isClearTypeRamp && sat <= MathF.Max(210.0f, maxSatBF + 125.0f)));
                            float w = (isClearTypeSafe && hasValidLuma) ? wLuma : wProj;

                            float alpha = Math.Clamp((w - InkNoiseFloor) / InkStretchRange, 0.0f, 1.0f);
                            if (!isClearTypeSafe && perpDist > PerpColorGuardStart)
                            {
                                alpha *= Math.Clamp(1.0f - (perpDist - PerpColorGuardStart) / PerpColorGuardSpan, 0.0f, 1.0f);
                            }

                            float k = alpha * (cov * (1.0f / 255.0f)) * textAlphaNorm;
                            bool clearShallowFringe = m.BgStd <= PureBgStdThreshold && isClearTypeSafe && maxChannelW > 0.08f;
                            if (k > 0.02f || clearShallowFringe)
                            {
                                // 理论纯净底色 cleanBg（未染原字色）
                                float cleanB = m.BgB;
                                float cleanG = m.BgG;
                                float cleanR = m.BgR;
                                if (fillA > 0)
                                {
                                    float fa = fillA * (1.0f / 255.0f);
                                    float invFa = 1.0f - fa;
                                    cleanB = (cleanB * csB) * fa + cleanB * invFa;
                                    cleanG = (cleanG * csG) * fa + cleanG * invFa;
                                    cleanR = (cleanR * csR) * fa + cleanR * invFa;
                                }

                                int curA = dstRow[3];
                                float afterB = dstRow[0];
                                float afterG = dstRow[1];
                                float afterR = dstRow[2];
                                if (dstIsPremul && curA > 0 && curA < 255)
                                {
                                    float invCur = 255.0f / curA;
                                    afterB = Math.Min(255.0f, afterB * invCur);
                                    afterG = Math.Min(255.0f, afterG * invCur);
                                    afterR = Math.Min(255.0f, afterR * invCur);
                                }

                                float baseB, baseG, baseR;
                                if (m.BgStd <= PureBgStdThreshold)
                                {
                                    baseB = cleanB;
                                    baseG = cleanG;
                                    baseR = cleanR;
                                }
                                else
                                {
                                    float blend = Math.Clamp(k * 2.5f, 0.0f, 1.0f);
                                    float invBlend = 1.0f - blend;
                                    baseB = afterB * invBlend + cleanB * blend;
                                    baseG = afterG * invBlend + cleanG * blend;
                                    baseR = afterR * invBlend + cleanR * blend;
                                }

                                float invK = 1.0f - k;
                                float outB = baseB * invK + tcB * k;
                                float outG = baseG * invK + tcG * k;
                                float outR = baseR * invK + tcR * k;

                                if (curA == 255 || !dstIsPremul)
                                {
                                    dstRow[0] = (byte)Math.Clamp((int)(outB + 0.5f), 0, 255);
                                    dstRow[1] = (byte)Math.Clamp((int)(outG + 0.5f), 0, 255);
                                    dstRow[2] = (byte)Math.Clamp((int)(outR + 0.5f), 0, 255);
                                }
                                else if (curA > 0)
                                {
                                    float curScale = curA * (1.0f / 255.0f);
                                    dstRow[0] = (byte)Math.Clamp((int)(outB * curScale + 0.5f), 0, curA);
                                    dstRow[1] = (byte)Math.Clamp((int)(outG * curScale + 0.5f), 0, curA);
                                    dstRow[2] = (byte)Math.Clamp((int)(outR * curScale + 0.5f), 0, curA);
                                }
                            }
                        }
                    }

                    dstRow += 4;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mergedCov);
            if (runOwner.Length > 0)
                ArrayPool<int>.Shared.Return(runOwner);
        }
    }

    /// <summary>
    /// 使用 stackalloc 256 桶直方图 O(N) 零分配估计局部背景色 B、背景标准差 BgStd 与前景文字芯色 F。
    /// </summary>
    private static unsafe BgFgModel EstimateBgFg(
        byte* dstScan0,
        int dstStride,
        int dstWidth,
        int dstHeight,
        int dstOriginX,
        int dstOriginY,
        bool dstIsPremul,
        RectangleF baseRect)
    {
        int x0 = Math.Clamp((int)MathF.Floor(baseRect.Left - dstOriginX), 0, dstWidth - 1);
        int y0 = Math.Clamp((int)MathF.Floor(baseRect.Top - dstOriginY), 0, dstHeight - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(baseRect.Right - dstOriginX), 0, dstWidth - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(baseRect.Bottom - dstOriginY), 0, dstHeight - 1);
        if (x1 <= x0 || y1 <= y0) return default;

        Span<int> histB = stackalloc int[256];
        Span<int> histG = stackalloc int[256];
        Span<int> histR = stackalloc int[256];

        // 外扩 2..3px 采样环
        int ox0 = Math.Max(0, x0 - 3);
        int oy0 = Math.Max(0, y0 - 3);
        int ox1 = Math.Min(dstWidth - 1, x1 + 3);
        int oy1 = Math.Min(dstHeight - 1, y1 + 3);
        int outerCount = 0;

        for (int y = oy0; y <= oy1; y++)
        {
            byte* row = dstScan0 + (long)y * dstStride;
            for (int x = ox0; x <= ox1; x++)
            {
                if (x >= x0 - 1 && x <= x1 + 1 && y >= y0 - 1 && y <= y1 + 1) continue;
                ReadStraightPixel(row + x * 4, dstIsPremul, out byte b, out byte g, out byte r, out byte a);
                if (a < 16) continue;
                histB[b]++;
                histG[g]++;
                histR[r]++;
                outerCount++;
            }
        }

        float bgB = 0.0f, bgG = 0.0f, bgR = 0.0f, bgStd = 0.0f;
        bool hasOuter = outerCount > 0;
        if (hasOuter)
        {
            bgB = HistMedian(histB, outerCount);
            bgG = HistMedian(histG, outerCount);
            bgR = HistMedian(histR, outerCount);
            bgStd = HistStd(histB, histG, histR, outerCount, bgB, bgG, bgR);
        }

        // 外环方差过高（紧贴细边框/胶囊）时回退内缘 2px 取方差更小的一侧
        if (!hasOuter || bgStd > RingStdThreshold)
        {
            histB.Clear();
            histG.Clear();
            histR.Clear();
            int innerCount = 0;

            for (int y = y0; y <= y1; y++)
            {
                byte* row = dstScan0 + (long)y * dstStride;
                for (int x = x0; x <= x1; x++)
                {
                    if (x > x0 + 1 && x < x1 - 1 && y > y0 + 1 && y < y1 - 1) continue;
                    ReadStraightPixel(row + x * 4, dstIsPremul, out byte b, out byte g, out byte r, out byte a);
                    if (a < 16) continue;
                    histB[b]++;
                    histG[g]++;
                    histR[r]++;
                    innerCount++;
                }
            }

            if (innerCount > 0)
            {
                float inBgB = HistMedian(histB, innerCount);
                float inBgG = HistMedian(histG, innerCount);
                float inBgR = HistMedian(histR, innerCount);
                float inStd = HistStd(histB, histG, histR, innerCount, inBgB, inBgG, inBgR);
                if (!hasOuter || inStd < bgStd)
                {
                    bgB = inBgB;
                    bgG = inBgG;
                    bgR = inBgR;
                    bgStd = inStd;
                    hasOuter = true;
                }
            }
        }

        if (!hasOuter) return default;

        // O(N) 距离直方图求 p88..p98 区间
        const float MaxRgbDist = 441.673f; // sqrt(255^2 * 3)
        const float DistToBin = 255.0f / MaxRgbDist;

        Span<int> histDist = stackalloc int[256];
        int area = (x1 - x0 + 1) * (y1 - y0 + 1);
        int step = area > 40000 ? 2 : 1;
        int totalSamples = 0;

        for (int y = y0; y <= y1; y += step)
        {
            byte* row = dstScan0 + (long)y * dstStride;
            for (int x = x0; x <= x1; x += step)
            {
                ReadStraightPixel(row + x * 4, dstIsPremul, out byte b, out byte g, out byte r, out byte a);
                if (a < 16) continue;
                float db = b - bgB;
                float dg = g - bgG;
                float dr = r - bgR;
                int bin = Math.Clamp((int)(MathF.Sqrt(db * db + dg * dg + dr * dr) * DistToBin), 0, 255);
                histDist[bin]++;
                totalSamples++;
            }
        }

        if (totalSamples < MinContrastSamples) return default;

        int binLo = HistPercentileBin(histDist, totalSamples, 0.88f);
        int binHi = Math.Max(binLo, HistPercentileBin(histDist, totalSamples, 0.98f));

        // 统计落在 [binLo..binHi] 区间样本的 RGB 中位数作为前景文字芯色 F
        histB.Clear();
        histG.Clear();
        histR.Clear();
        int fgCount = 0;

        for (int y = y0; y <= y1; y += step)
        {
            byte* row = dstScan0 + (long)y * dstStride;
            for (int x = x0; x <= x1; x += step)
            {
                ReadStraightPixel(row + x * 4, dstIsPremul, out byte b, out byte g, out byte r, out byte a);
                if (a < 16) continue;
                float db = b - bgB;
                float dg = g - bgG;
                float dr = r - bgR;
                int bin = Math.Clamp((int)(MathF.Sqrt(db * db + dg * dg + dr * dr) * DistToBin), 0, 255);
                if (bin < binLo || bin > binHi) continue;
                histB[b]++;
                histG[g]++;
                histR[r]++;
                fgCount++;
            }
        }

        if (fgCount == 0) return default;

        float fgB = HistMedian(histB, fgCount);
        float fgG = HistMedian(histG, fgCount);
        float fgR = HistMedian(histR, fgCount);

        float vx = fgB - bgB;
        float vy = fgG - bgG;
        float vz = fgR - bgR;
        if (vx * vx + vy * vy + vz * vz < MinColorContrast * MinColorContrast) return default;

        return new BgFgModel(bgB, bgG, bgR, fgB, fgG, fgR, bgStd);
    }

    private static float HistMedian(Span<int> hist, int count)
    {
        int target = count / 2;
        int acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc > target) return i;
        }
        return 0.0f;
    }

    private static int HistPercentileBin(Span<int> hist, int count, float pct)
    {
        int target = Math.Clamp((int)(count * pct), 0, count - 1);
        int acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc > target) return i;
        }
        return 255;
    }

    private static float HistStd(Span<int> histB, Span<int> histG, Span<int> histR, int count, float medB, float medG, float medR)
    {
        double sumSq = 0.0;
        for (int i = 0; i < 256; i++)
        {
            if (histB[i] != 0)
            {
                double d = i - medB;
                sumSq += histB[i] * d * d;
            }
            if (histG[i] != 0)
            {
                double d = i - medG;
                sumSq += histG[i] * d * d;
            }
            if (histR[i] != 0)
            {
                double d = i - medR;
                sumSq += histR[i] * d * d;
            }
        }
        return (float)Math.Sqrt(sumSq / (3.0 * count));
    }

    private static unsafe void ReadStraightPixel(byte* p, bool isPremul, out byte b, out byte g, out byte r, out byte a)
    {
        b = p[0];
        g = p[1];
        r = p[2];
        a = p[3];
        if (isPremul && a > 0 && a < 255)
        {
            float inv = 255.0f / a;
            b = (byte)Math.Min(255, (int)(b * inv + 0.5f));
            g = (byte)Math.Min(255, (int)(g * inv + 0.5f));
            r = (byte)Math.Min(255, (int)(r * inv + 0.5f));
        }
    }

    private static float Dist(PointF a, PointF b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
