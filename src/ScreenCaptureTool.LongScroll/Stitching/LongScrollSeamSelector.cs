using System.Drawing;
using System.Drawing.Imaging;
using System.Buffers;
using System.Runtime.InteropServices;

namespace ScreenCaptureTool.LongScroll.Stitching;

/// <summary>在实际画布与当前帧的重叠区内避开局部异步绘制，保留整行原像素。</summary>
internal static class LongScrollSeamSelector
{
    internal readonly record struct SeamRefinementResult(
        bool Accepted,
        int AdjustedOverflow,
        int CutPosition,
        int ShiftApplied,
        string Diagnostics);

    private static unsafe int MaxChannelDiff(byte* a, byte* b)
    {
        int db = Math.Abs(a[0] - b[0]);
        int dg = Math.Abs(a[1] - b[1]);
        int dr = Math.Abs(a[2] - b[2]);
        return Math.Max(db, Math.Max(dg, dr));
    }

    /// <summary>
    /// 在真正写入画布之前，直接拿当前帧与画布边界（_strips 合成后的真实像素）做局部重对齐
    /// 与边缘感知硬门禁验证，并在受控小重叠窗口内优先将接缝落于行间空白带。
    /// 若找不到可信对齐或接缝全段严重失配，返回 Accepted=false 否决本次写入，防止切文字重影。
    /// </summary>
    internal static unsafe SeamRefinementResult RefineAndSelectSeam(
        IReadOnlyList<StitchedStrip> strips,
        Bitmap current,
        int totalCanvasHeight,
        int rawOverflow,
        int remainingBudget,
        bool isTopAppend,
        int staticLeading,
        int staticTrailing,
        ImageStitcher.CrossAxisMask? crossMask = null,
        int maxSearchShift = 16)
    {
        const int TargetCompareBand = 960;
        int maxSeamOverlap = Math.Clamp(current.Height / 3, 120, 260);
        const int FloatingZoneMaxOverlap = 180;
        const int FloatingSafetyPad = 16;
        const int GuardHalf = 4;

        if (strips == null || strips.Count == 0 || current == null || totalCanvasHeight <= 0
            || rawOverflow <= 0 || remainingBudget <= 0 || current.Height <= 32 || current.Width < 8)
        {
            return new SeamRefinementResult(false, rawOverflow, 0, 0, "InvalidArgs");
        }

        staticLeading = Math.Clamp(staticLeading, 0, current.Height);
        staticTrailing = Math.Clamp(staticTrailing, 0, current.Height - staticLeading);
        if (current.Height - staticLeading - staticTrailing <= 24)
        {
            return new SeamRefinementResult(false, rawOverflow, 0, 0, "ViewportTooSmall");
        }

        ImageStitcher.CrossAxisMask active = (crossMask ?? ImageStitcher.CrossAxisMask.Full(current.Width)).Clamp(current.Width);
        int crossStart = active.Start;
        int crossEnd = active.End;
        int activeWidth = crossEnd - crossStart;
        if (activeWidth < 8)
        {
            return new SeamRefinementResult(false, rawOverflow, 0, 0, "InvalidCrossMask");
        }

        maxSearchShift = Math.Clamp(maxSearchShift, 0, 32);
        int snapLen = Math.Min(totalCanvasHeight, Math.Min(current.Height, TargetCompareBand + maxSearchShift));
        if (snapLen < 20)
        {
            return new SeamRefinementResult(false, rawOverflow, 0, 0, "CanvasTooShort");
        }

        int snapStart = isTopAppend ? 0 : totalCanvasHeight - snapLen;
        int rowBytes = checked(current.Width * 4);
        int canvasBufSize = checked(rowBytes * snapLen);
        byte[] canvasBuf = ArrayPool<byte>.Shared.Rent(canvasBufSize);
        bool[] hasCanvasRow = ArrayPool<bool>.Shared.Rent(snapLen);
        Array.Clear(hasCanvasRow, 0, snapLen);
        BitmapData? currentData = null;

        try
        {
            // 按绘制顺序逆序收集画布边界像素（后画条带覆盖先画条带）
            int[] owners = ArrayPool<int>.Shared.Rent(snapLen);
            try
            {
                for (int i = 0; i < snapLen; i++) owners[i] = -1;
                int missing = snapLen;
                for (int i = strips.Count - 1; i >= 0 && missing > 0; i--)
                {
                    StitchedStrip strip = strips[i];
                    int first = Math.Max(snapStart, strip.AlongStart);
                    int last = Math.Min(snapStart + snapLen, strip.AlongEnd);
                    for (int y = first; y < last; y++)
                    {
                        int idx = y - snapStart;
                        if (owners[idx] < 0)
                        {
                            owners[idx] = i;
                            missing--;
                        }
                    }
                }

                for (int first = 0; first < snapLen; first++)
                {
                    int owner = owners[first];
                    if (owner < 0) continue;
                    StitchedStrip strip = strips[owner];
                    int last = first;
                    for (int i = first + 1; i < snapLen; i++)
                        if (owners[i] == owner) last = i;

                    int stripStartY = snapStart + first - strip.AlongStart;
                    int copyRows = last - first + 1;
                    if (stripStartY < 0 || stripStartY + copyRows > strip.Bitmap.Height) continue;

                    lock (StitchedStrip.GetBitmapSyncRoot(strip.Bitmap))
                    {
                        BitmapData stripData = strip.Bitmap.LockBits(
                            new Rectangle(0, stripStartY, current.Width, copyRows),
                            ImageLockMode.ReadOnly,
                            ImageStitcher.LockReadFormat);
                        try
                        {
                            for (int i = first; i <= last; i++)
                            {
                                if (owners[i] != owner) continue;
                                Marshal.Copy(stripData.Scan0 + (i - first) * stripData.Stride, canvasBuf, i * rowBytes, rowBytes);
                                hasCanvasRow[i] = true;
                                owners[i] = -1;
                            }
                        }
                        finally { strip.Bitmap.UnlockBits(stripData); }
                    }
                }
            }
            finally { ArrayPool<int>.Shared.Return(owners); }

            currentData = current.LockBits(
                new Rectangle(0, 0, current.Width, current.Height),
                ImageLockMode.ReadOnly,
                ImageStitcher.LockReadFormat);
            byte* curBase = (byte*)currentData.Scan0;
            int curStride = currentData.Stride;

            fixed (byte* cnvBase = canvasBuf)
            {
                byte* cnvPtr = cnvBase;
                ImageStitcher.OverlapQuality EvaluateShift(int shift)
                {
                    int candOverflow = rawOverflow + shift;
                    if (candOverflow < 1 || candOverflow > remainingBudget)
                        return ImageStitcher.OverlapQuality.Invalid;
                    if (candOverflow > current.Height - staticLeading - staticTrailing - 24)
                        return ImageStitcher.OverlapQuality.Invalid;

                    int avail;
                    int curAnchor;
                    int bufAnchor;
                    if (!isTopAppend)
                    {
                        curAnchor = current.Height - staticTrailing - candOverflow;
                        avail = Math.Min(curAnchor - staticLeading, snapLen);
                        bufAnchor = snapLen;
                    }
                    else
                    {
                        curAnchor = staticLeading + candOverflow;
                        avail = Math.Min((current.Height - staticTrailing) - curAnchor, snapLen);
                        bufAnchor = 0;
                    }

                    if (avail < 20) return ImageStitcher.OverlapQuality.Invalid;
                    int stepAlong = Math.Max(1, avail / 120);
                    int stepCross = Math.Max(1, activeWidth / 96);

                    long madSum = 0;
                    long samples = 0;
                    long changed = 0;
                    long edgeDiffSum = 0;
                    int edgeSamples = 0;
                    int edgeMismatches = 0;

                    Span<int> tileSamples = stackalloc int[ImageStitcher.TileCount];
                    Span<long> tileLumSum = stackalloc long[ImageStitcher.TileCount];
                    Span<int> tileEdgeSamples = stackalloc int[ImageStitcher.TileCount];
                    Span<long> tileEdgeDiffSum = stackalloc long[ImageStitcher.TileCount];
                    Span<int> tileEdgeMismatches = stackalloc int[ImageStitcher.TileCount];

                    for (int k = 0; k < avail; k += stepAlong)
                    {
                        int curY = isTopAppend ? (curAnchor + k) : (curAnchor - 1 - k);
                        int bufY = isTopAppend ? (bufAnchor + k) : (bufAnchor - 1 - k);
                        if (bufY < 0 || bufY >= snapLen || !hasCanvasRow[bufY]) continue;

                        int tAlong = Math.Clamp((int)(((long)k * ImageStitcher.TileGridAlong) / avail), 0, ImageStitcher.TileGridAlong - 1);
                        int tAlongBase = tAlong * ImageStitcher.TileGridCross;

                        byte* curRow = curBase + curY * curStride;
                        byte* cnvRow = cnvPtr + bufY * rowBytes;
                        bool hasVertPrev = curY > 0 && bufY > 0 && hasCanvasRow[bufY - 1];
                        byte* curPrevRow = hasVertPrev ? curRow - curStride : null;
                        byte* cnvPrevRow = hasVertPrev ? cnvRow - rowBytes : null;

                        for (int x = crossStart; x < crossEnd; x += stepCross)
                        {
                            int tCross = Math.Clamp((int)(((long)(x - crossStart) * ImageStitcher.TileGridCross) / activeWidth), 0, ImageStitcher.TileGridCross - 1);
                            int tileIdx = tAlongBase + tCross;

                            byte* a = curRow + x * 4;
                            byte* b = cnvRow + x * 4;
                            int la = (a[0] * 114 + a[1] * 587 + a[2] * 299) / 1000;
                            int lb = (b[0] * 114 + b[1] * 587 + b[2] * 299) / 1000;
                            int lDiff = Math.Abs(la - lb);
                            madSum += lDiff;
                            samples++;
                            tileSamples[tileIdx]++;
                            tileLumSum[tileIdx] += lDiff;

                            int rgbDiff = MaxChannelDiff(a, b);
                            if (rgbDiff > 22) changed++;

                            int gradA = 0;
                            int gradB = 0;
                            if (x > crossStart)
                            {
                                gradA = MaxChannelDiff(a, a - 4);
                                gradB = MaxChannelDiff(b, b - 4);
                            }
                            if (hasVertPrev)
                            {
                                int gva = MaxChannelDiff(a, curPrevRow + x * 4);
                                int gvb = MaxChannelDiff(b, cnvPrevRow + x * 4);
                                if (gva > gradA) gradA = gva;
                                if (gvb > gradB) gradB = gvb;
                            }
                            if (Math.Max(gradA, gradB) >= 20)
                            {
                                edgeSamples++;
                                edgeDiffSum += rgbDiff;
                                tileEdgeSamples[tileIdx]++;
                                tileEdgeDiffSum[tileIdx] += rgbDiff;
                                if (rgbDiff > 28)
                                {
                                    edgeMismatches++;
                                    tileEdgeMismatches[tileIdx]++;
                                }
                            }
                        }
                    }

                    if (samples == 0) return ImageStitcher.OverlapQuality.Invalid;
                    double fullMad = madSum / (double)samples;
                    double edgeMad = edgeSamples > 0 ? edgeDiffSum / (double)edgeSamples : 0.0;
                    double edgeMis = edgeSamples > 0 ? edgeMismatches / (double)edgeSamples : 0.0;
                    ImageStitcher.SummarizeTileConsensus(
                        tileSamples, tileLumSum, tileEdgeSamples, tileEdgeDiffSum, tileEdgeMismatches,
                        fullMad, edgeMad, edgeMis,
                        out double fullRobustMad,
                        out double bestHalfEdgeMad,
                        out double bestHalfEdgeMis,
                        out double inlierTileRatio,
                        out int texturedTiles);
                    return new ImageStitcher.OverlapQuality(
                        fullMad,
                        fullRobustMad,
                        edgeMad,
                        edgeMis,
                        edgeSamples,
                        changed / (double)samples,
                        fullRobustMad,
                        bestHalfEdgeMad,
                        bestHalfEdgeMis,
                        inlierTileRatio,
                        texturedTiles);
                }

                // 快速路径：shift=0 已经像素级贴合时跳过邻域搜索
                int bestShift = 0;
                ImageStitcher.OverlapQuality bestQ = EvaluateShift(0);
                double bestScore = ImageStitcher.ComputeAlignmentCost(bestQ);

                bool fastAccept = bestQ.TexturedTiles >= 4
                    ? double.IsFinite(bestQ.FullRobustMad)
                        && bestQ.FullRobustMad <= 2.0
                        && bestQ.InlierTileRatio >= 0.65
                        && bestQ.BestHalfEdgeMad <= 8.0
                        && bestQ.BestHalfEdgeMismatchRatio <= 0.05
                    : double.IsFinite(bestQ.FullMad)
                        && bestQ.FullMad <= 1.2
                        && (bestQ.EdgeSamples < 16 || (bestQ.EdgeMad <= 6.0 && bestQ.EdgeMismatchRatio <= 0.03));

                if (!fastAccept && maxSearchShift > 0)
                {
                    // 1px 细笔画文字的对齐谷底可能只有 1px 宽，粗步长 2 会跳过奇数偏移（如 -7px）。
                    // fastAccept=true 的常规帧根本不会进入这里，异常帧直接逐像素扫描 ±maxSearchShift。
                    for (int s = -maxSearchShift; s <= maxSearchShift; s++)
                    {
                        if (s == 0) continue;
                        ImageStitcher.OverlapQuality q = EvaluateShift(s);
                        double score = ImageStitcher.ComputeAlignmentCost(q) + Math.Abs(s) * 0.05;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestShift = s;
                            bestQ = q;
                        }
                    }
                }

                // 画布尾部硬门禁：分块共识通过才放行，既免疫局部 GIF/悬浮按钮，又拦截全局错位
                bool gateOk;
                if (bestQ.TexturedTiles >= 4)
                {
                    gateOk = double.IsFinite(bestQ.FullRobustMad)
                        && bestQ.FullRobustMad <= 14.0
                        && bestQ.InlierTileRatio >= 0.35
                        && bestQ.BestHalfEdgeMad <= 24.0
                        && bestQ.BestHalfEdgeMismatchRatio <= 0.22;
                }
                else if (bestQ.EdgeSamples >= 16)
                {
                    gateOk = double.IsFinite(bestQ.FullMad)
                        && bestQ.FullMad <= 14.0
                        && bestQ.EdgeMad <= 24.0
                        && bestQ.EdgeMismatchRatio <= 0.22;
                }
                else
                {
                    gateOk = double.IsFinite(bestQ.FullMad) && bestQ.FullMad <= 14.0;
                }
                if (!gateOk)
                {
                    return new SeamRefinementResult(
                        false,
                        rawOverflow,
                        0,
                        0,
                        $"CanvasTailReject shift={bestShift} full={bestQ.FullMad:F1} rFull={bestQ.FullRobustMad:F1} inlier={bestQ.InlierTileRatio:F2} bEdge={bestQ.BestHalfEdgeMad:F1} bMis={bestQ.BestHalfEdgeMismatchRatio:F2} edge={bestQ.EdgeMad:F1} mis={bestQ.EdgeMismatchRatio:F2}");
                }

                int adjustedOverflow = rawOverflow + bestShift;
                int minOverlap = !isTopAppend && staticTrailing > 0 ? staticTrailing + 12 : 8;
                int searchStart;
                int searchEnd;
                int anchorPos;
                if (!isTopAppend)
                {
                    anchorPos = current.Height - staticTrailing - adjustedOverflow;
                    int availOverlap = anchorPos - staticLeading;
                    if (availOverlap < minOverlap)
                    {
                        int directCut = Math.Max(staticLeading, anchorPos - Math.Max(0, availOverlap));
                        return new SeamRefinementResult(
                            true,
                            adjustedOverflow,
                            directCut,
                            bestShift,
                            $"shift={bestShift} direct full={bestQ.FullMad:F1} edge={bestQ.EdgeMad:F1}");
                    }
                    int maxOv = Math.Min(maxSeamOverlap, Math.Min(availOverlap, snapLen));
                    searchStart = Math.Max(staticLeading, anchorPos - maxOv);
                    searchEnd = Math.Min(anchorPos, anchorPos - minOverlap + 1);
                }
                else
                {
                    anchorPos = staticLeading + adjustedOverflow;
                    int availOverlap = (current.Height - staticTrailing) - anchorPos;
                    if (availOverlap < minOverlap)
                    {
                        int directCut = Math.Min(current.Height - staticTrailing, anchorPos + Math.Max(0, availOverlap));
                        return new SeamRefinementResult(
                            true,
                            adjustedOverflow,
                            directCut,
                            bestShift,
                            $"shift={bestShift} direct full={bestQ.FullMad:F1} edge={bestQ.EdgeMad:F1}");
                    }
                    int maxOv = Math.Min(maxSeamOverlap, Math.Min(availOverlap, snapLen));
                    searchStart = Math.Max(anchorPos, anchorPos + minOverlap);
                    searchEnd = Math.Min(current.Height - staticTrailing, anchorPos + maxOv + 1);
                }

                int len = searchEnd - searchStart;
                if (len <= 0)
                {
                    return new SeamRefinementResult(
                        true,
                        adjustedOverflow,
                        anchorPos,
                        bestShift,
                        $"shift={bestShift} emptySeam full={bestQ.FullMad:F1}");
                }

                int[] changedCount = ArrayPool<int>.Shared.Rent(len);
                int[] subtleChangedCount = ArrayPool<int>.Shared.Rent(len);
                int[] edgeCount = ArrayPool<int>.Shared.Rent(len);
                try
                {
                    for (int i = 0; i < len; i++)
                    {
                        int curY = searchStart + i;
                        int bufY = !isTopAppend
                            ? snapLen - (anchorPos - curY)
                            : curY - anchorPos;
                        if (bufY < 0 || bufY >= snapLen || !hasCanvasRow[bufY])
                        {
                            changedCount[i] = activeWidth;
                            subtleChangedCount[i] = activeWidth;
                            edgeCount[i] = activeWidth;
                            continue;
                        }

                        byte* curRow = curBase + curY * curStride;
                        byte* cnvRow = cnvBase + bufY * rowBytes;
                        byte* prevRow = curY > 0 ? curRow - curStride : null;
                        int rowChanged = 0;
                        int rowSubtleChanged = 0;
                        int rowEdges = 0;

                        for (int x = crossStart; x < crossEnd; x++)
                        {
                            byte* a = curRow + x * 4;
                            byte* b = cnvRow + x * 4;
                            if (((*(uint*)a ^ *(uint*)b) & 0x00ffffff) != 0)
                            {
                                int diff = MaxChannelDiff(a, b);
                                if (diff > 18) rowChanged++;
                                if (diff > 7) rowSubtleChanged++;
                            }

                            bool isEdge = false;
                            if (x > crossStart && MaxChannelDiff(a, a - 4) > 18) isEdge = true;
                            else if (prevRow != null && MaxChannelDiff(a, prevRow + x * 4) > 18) isEdge = true;
                            if (isEdge) rowEdges++;
                        }

                        changedCount[i] = rowChanged;
                        subtleChangedCount[i] = rowSubtleChanged;
                        edgeCount[i] = rowEdges;
                    }

                    int allowedRowChanged = Math.Max(2, activeWidth / 120);
                    int minSubtleWidth = Math.Max(14, activeWidth / 28);
                    int allowedSubtleClean = Math.Max(8, activeWidth / 40);
                    int maxLocalizedDiff = (int)(activeWidth * 0.45);
                    int maxFloatingChangedOverlap = 0;
                    for (int i = 0; i < len; i++)
                    {
                        int curY = searchStart + i;
                        int overlap = Math.Abs(anchorPos - curY);
                        if (overlap > FloatingZoneMaxOverlap) continue;
                        bool strongLocal = changedCount[i] > allowedRowChanged && changedCount[i] <= maxLocalizedDiff;
                        bool subtleLocal = subtleChangedCount[i] >= minSubtleWidth && subtleChangedCount[i] <= maxLocalizedDiff;
                        if (strongLocal || subtleLocal)
                        {
                            if (overlap > maxFloatingChangedOverlap) maxFloatingChangedOverlap = overlap;
                        }
                    }
                    int safeClearOverlap = maxFloatingChangedOverlap > 0
                        ? maxFloatingChangedOverlap + FloatingSafetyPad
                        : 0;

                    int bestAboveFloatIdx = -1;
                    int bestAboveFloatEdge = int.MaxValue;
                    int bestAboveFloatOverlap = int.MaxValue;

                    int bestAboveFloatRelaxedIdx = -1;
                    int bestAboveFloatRelaxedEdge = int.MaxValue;
                    int bestAboveFloatRelaxedOverlap = int.MaxValue;

                    int bestAnyCleanIdx = -1;
                    int bestAnyCleanEdge = int.MaxValue;
                    int bestAnyCleanOverlap = int.MaxValue;

                    int bestFallbackAboveFloatIdx = -1;
                    long bestFallbackAboveFloatCost = long.MaxValue;
                    int bestFallbackAboveFloatOverlap = int.MaxValue;

                    int bestFallbackIdx = -1;
                    long bestFallbackCost = long.MaxValue;
                    int bestFallbackOverlap = int.MaxValue;

                    for (int i = 0; i < len; i++)
                    {
                        int wStart = Math.Max(0, i - GuardHalf);
                        int wEnd = Math.Min(len - 1, i + GuardHalf);
                        int windowCount = wEnd - wStart + 1;
                        bool clean = true;
                        bool subtleClean = true;
                        int windowChanged = 0;
                        int windowEdge = 0;
                        for (int j = wStart; j <= wEnd; j++)
                        {
                            int ch = changedCount[j];
                            int sub = subtleChangedCount[j];
                            windowChanged += ch;
                            windowEdge += edgeCount[j];
                            if (ch > allowedRowChanged) clean = false;
                            if (sub > allowedSubtleClean) subtleClean = false;
                        }

                        int curY = searchStart + i;
                        int overlap = Math.Abs(anchorPos - curY);
                        int normalizedEdge = windowEdge / Math.Max(1, windowCount);
                        if (clean)
                        {
                            if (normalizedEdge < bestAnyCleanEdge
                                || (normalizedEdge == bestAnyCleanEdge && overlap < bestAnyCleanOverlap))
                            {
                                bestAnyCleanIdx = i;
                                bestAnyCleanEdge = normalizedEdge;
                                bestAnyCleanOverlap = overlap;
                            }

                            if (overlap >= safeClearOverlap)
                            {
                                if (normalizedEdge < bestAboveFloatRelaxedEdge
                                    || (normalizedEdge == bestAboveFloatRelaxedEdge && overlap < bestAboveFloatRelaxedOverlap))
                                {
                                    bestAboveFloatRelaxedIdx = i;
                                    bestAboveFloatRelaxedEdge = normalizedEdge;
                                    bestAboveFloatRelaxedOverlap = overlap;
                                }

                                if (subtleClean
                                    && (normalizedEdge < bestAboveFloatEdge
                                        || (normalizedEdge == bestAboveFloatEdge && overlap < bestAboveFloatOverlap)))
                                {
                                    bestAboveFloatIdx = i;
                                    bestAboveFloatEdge = normalizedEdge;
                                    bestAboveFloatOverlap = overlap;
                                }
                            }
                        }

                        long fallbackCost = (long)windowChanged * 8 + windowEdge;
                        fallbackCost /= Math.Max(1, windowCount);
                        if (fallbackCost < bestFallbackCost
                            || (fallbackCost == bestFallbackCost && overlap < bestFallbackOverlap))
                        {
                            bestFallbackIdx = i;
                            bestFallbackCost = fallbackCost;
                            bestFallbackOverlap = overlap;
                        }

                        if (overlap >= safeClearOverlap
                            && (fallbackCost < bestFallbackAboveFloatCost
                                || (fallbackCost == bestFallbackAboveFloatCost && overlap < bestFallbackAboveFloatOverlap)))
                        {
                            bestFallbackAboveFloatIdx = i;
                            bestFallbackAboveFloatCost = fallbackCost;
                            bestFallbackAboveFloatOverlap = overlap;
                        }
                    }

                    int chosenCleanIdx;
                    int chosenEdge;
                    int chosenOv;
                    if (safeClearOverlap > 0 && bestAboveFloatIdx >= 0)
                    {
                        chosenCleanIdx = bestAboveFloatIdx;
                        chosenEdge = bestAboveFloatEdge;
                        chosenOv = bestAboveFloatOverlap;
                    }
                    else if (safeClearOverlap > 0 && bestAboveFloatRelaxedIdx >= 0)
                    {
                        chosenCleanIdx = bestAboveFloatRelaxedIdx;
                        chosenEdge = bestAboveFloatRelaxedEdge;
                        chosenOv = bestAboveFloatRelaxedOverlap;
                    }
                    else
                    {
                        chosenCleanIdx = bestAnyCleanIdx;
                        chosenEdge = bestAnyCleanEdge;
                        chosenOv = bestAnyCleanOverlap;
                    }

                    if (chosenCleanIdx >= 0)
                    {
                        return new SeamRefinementResult(
                            true,
                            adjustedOverflow,
                            searchStart + chosenCleanIdx,
                            bestShift,
                            $"shift={bestShift} clean edge={chosenEdge} ov={chosenOv} floatOv={maxFloatingChangedOverlap} full={bestQ.FullMad:F1}");
                    }

                    int chosenFallbackIdx = safeClearOverlap > 0 && bestFallbackAboveFloatIdx >= 0
                        ? bestFallbackAboveFloatIdx
                        : bestFallbackIdx;
                    int chosenFallbackOv = chosenFallbackIdx == bestFallbackAboveFloatIdx
                        ? bestFallbackAboveFloatOverlap
                        : bestFallbackOverlap;
                    if (chosenFallbackIdx >= 0)
                    {
                        double rowChangedRatio = changedCount[chosenFallbackIdx] / (double)activeWidth;
                        if (rowChangedRatio > 0.45 && (bestQ.TexturedTiles < 4 || bestQ.InlierTileRatio < 0.60))
                        {
                            return new SeamRefinementResult(
                                false,
                                rawOverflow,
                                0,
                                0,
                                $"SeamDiverged shift={bestShift} rowChanged={rowChangedRatio:F2} inlier={bestQ.InlierTileRatio:F2} rFull={bestQ.FullRobustMad:F1}");
                        }

                        return new SeamRefinementResult(
                            true,
                            adjustedOverflow,
                            searchStart + chosenFallbackIdx,
                            bestShift,
                            $"shift={bestShift} fallback rowCh={rowChangedRatio:F2} ov={chosenFallbackOv} floatOv={maxFloatingChangedOverlap} inlier={bestQ.InlierTileRatio:F2}");
                    }

                    return new SeamRefinementResult(
                        false,
                        rawOverflow,
                        0,
                        0,
                        $"NoSeamCandidate shift={bestShift}");
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(changedCount);
                    ArrayPool<int>.Shared.Return(subtleChangedCount);
                    ArrayPool<int>.Shared.Return(edgeCount);
                }
            }
        }
        finally
        {
            if (currentData != null) current.UnlockBits(currentData);
            ArrayPool<byte>.Shared.Return(canvasBuf);
            ArrayPool<bool>.Shared.Return(hasCanvasRow);
        }
    }

    public static unsafe int Select(IReadOnlyList<StitchedStrip> strips, Bitmap current,
        int canvasOffset, int desired, int minimum, int maximum)
    {
        // 不扫描或重建整张长图；最多比较接缝附近 512 行，且仅锁定实际可见条带。
        const int guard = 8;
        if (minimum >= maximum || current.Width < 3) return desired;
        int radius = Math.Clamp(current.Height / 4, 48, 256);
        int start = Math.Max(minimum, desired - radius);
        int end = Math.Min(maximum, desired + radius);
        int length = end - start;
        if (length < guard * 2) return desired;
        Span<int> owners = stackalloc int[length]; owners.Fill(-1);
        Span<int> changed = stackalloc int[length]; changed.Fill(int.MaxValue);
        Span<int> edges = stackalloc int[length]; edges.Clear();
        byte[] activeColumns = new byte[(current.Width + 15) / 16];
        int missing = length;
        // 后画条带覆盖先画条带：必须对比成品实际像素，不能只拿上一张原始捕获帧。
        for (int i = strips.Count - 1; i >= 0 && missing > 0; i--)
        {
            StitchedStrip strip = strips[i];
            int first = Math.Max(start, strip.AlongStart - canvasOffset);
            int last = Math.Min(end, strip.AlongEnd - canvasOffset);
            for (int y = first; y < last; y++)
                if (owners[y - start] < 0) { owners[y - start] = i; missing--; }
        }
        BitmapData? currentData = null;
        try
        {
            currentData = current.LockBits(new Rectangle(0, start, current.Width, length), ImageLockMode.ReadOnly, ImageStitcher.LockReadFormat);
            // 一条历史位图可能有多段可见，按条带合并 LockBits，避免逐行锁定。
            for (int first = 0; first < length; first++)
            {
                int owner = owners[first];
                if (owner < 0) continue;
                StitchedStrip strip = strips[owner];
                int last = first;
                for (int y = first + 1; y < length; y++) if (owners[y] == owner) last = y;
                int sourceStart = start + first + canvasOffset - strip.AlongStart;
                int rowBytes = checked(current.Width * 4);
                byte[] pixels = ArrayPool<byte>.Shared.Rent(checked(rowBytes * (last - first + 1)));
                try
                {
                    // 只在复制最多 512 行时占用原图，逐像素接缝分析在独立缓冲上进行，避免阻塞预览。
                    lock (StitchedStrip.GetBitmapSyncRoot(strip.Bitmap))
                    {
                        BitmapData data = strip.Bitmap.LockBits(new Rectangle(0, sourceStart, current.Width, last - first + 1), ImageLockMode.ReadOnly, ImageStitcher.LockReadFormat);
                        try
                        {
                            for (int y = first; y <= last; y++)
                                Marshal.Copy(data.Scan0 + (y - first) * data.Stride, pixels, (y - first) * rowBytes, rowBytes);
                        }
                        finally { strip.Bitmap.UnlockBits(data); }
                    }
                    fixed (byte* source = pixels)
                    for (int y = first; y <= last; y++)
                    {
                        if (owners[y] != owner) continue;
                        byte* a = (byte*)currentData.Scan0 + y * currentData.Stride;
                        byte* b = source + (y - first) * rowBytes;
                        int count = 0;
                        for (int x = 0; x < current.Width; x++, a += 4, b += 4)
                        {
                            if (((*(uint*)a ^ *(uint*)b) & 0x00ffffff) == 0) continue;
                            // 按像素计数，不能用整行平均把小头像/昵称的断层稀释掉。
                            if (Math.Abs(a[0] - b[0]) > 18 || Math.Abs(a[1] - b[1]) > 18 || Math.Abs(a[2] - b[2]) > 18)
                            {
                                count++;
                                int column = x / 16;
                                activeColumns[column] = 1;
                                if (column > 0) activeColumns[column - 1] = 1;
                                if (column + 1 < activeColumns.Length) activeColumns[column + 1] = 1;
                            }
                        }
                        changed[y] = count;
                        owners[y] = -1;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(pixels); }
            }
            // 两帧相同的纯色对象内部也可能被拼成长块；优先让接缝离开动态列中的对象轮廓。
            // 仅计算发生差异的列及其邻列，正文其他列的正常纹理不影响局部接缝。
            for (int y = 0; y < length; y++)
            {
                byte* row = (byte*)currentData.Scan0 + y * currentData.Stride;
                for (int column = 0; column < activeColumns.Length; column++)
                {
                    if (activeColumns[column] == 0) continue;
                    int lastX = Math.Min(current.Width, (column + 1) * 16);
                    for (int x = Math.Max(1, column * 16); x < lastX; x++)
                    {
                        byte* a = row + x * 4; byte* b = a - 4;
                        if (Math.Abs(a[0] - b[0]) > 18 || Math.Abs(a[1] - b[1]) > 18 || Math.Abs(a[2] - b[2]) > 18) edges[y]++;
                    }
                }
            }
        }
        catch
        {
            // 取像素失败仍沿用原边界，不能影响已通过严格验证的位移或追加预算。
            return desired;
        }
        finally { if (currentData != null) current.UnlockBits(currentData); }

        int best = desired, distance = int.MaxValue, texture = int.MaxValue, run = 0, edgeSum = 0;
        for (int y = 0; y < length; y++)
        {
            edgeSum += edges[y];
            if (y >= guard * 2) edgeSum -= edges[y - guard * 2];
            run = changed[y] < 3 ? run + 1 : 0;
            if (run < guard * 2) continue;
            // 要求接缝两边连续稳定，避免挑到文字/头像内部偶然相同的一行。
            int candidate = start + y + 1 - guard;
            int delta = Math.Abs(candidate - desired);
            if (edgeSum < texture || (edgeSum == texture && delta < distance))
            { best = candidate; distance = delta; texture = edgeSum; }
        }
        return best;
    }
}
