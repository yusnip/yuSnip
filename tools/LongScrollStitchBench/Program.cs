using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ScreenCaptureTool.LongScroll;
using ScreenCaptureTool.LongScroll.Stitching;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main()
    {
        Console.WriteLine("=== LongScrollStitchBench ===");
        RunScenario("1. Issue #127 Clone (414x2600 white list, 134px header, 55px footer, static border + scrollbar)", Scenario1_Issue127);
        RunScenario("2. Periodic Chat Bubbles (480x2400)", Scenario2_ChatBubbles);
        RunScenario("3. Smooth-Scroll Easing + Blinking Cursor", Scenario3_SmoothScrollCursor);
        RunScenario("4. Upward Scroll + Reverse Scroll", Scenario4_UpwardAndReverse);
        RunScenario("5. Low-Texture Soft Gradient + Sparse Text", Scenario5_LowTextureGradient);
        RunScenario("6. Horizontal Wide Table (2400x420)", Scenario6_HorizontalTable);
        RunScenario("7. Deliberate Misalignment Stress Test (+7, -6, +11, +35)", Scenario7_MisalignmentStress);
        RunScenario("8. QQ Chat (Fixed bars + Floating pill + Large GIF + Emoji)", Scenario8_QqChatGifAndFloating);
        RunLatencyBenchmarks();

        Console.WriteLine();
        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunScenario(string name, Action action)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            action();
            sw.Stop();
            _passed++;
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}");
            Console.WriteLine($"       {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // ---------- Synthetic Scene Generators ----------

    private static Bitmap RenderIssue127Content(int width, int totalContentH, int leftBorder, int rightScrollbar)
    {
        var bmp = new Bitmap(width, totalContentH, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.White);

        using var fontHeader = new Font("Segoe UI", 12, FontStyle.Bold);
        using var fontRow = new Font("Segoe UI", 10.5f, FontStyle.Regular);
        using var fontSmall = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        using var brushText = new SolidBrush(Color.FromArgb(38, 42, 50));
        using var brushMuted = new SolidBrush(Color.FromArgb(128, 134, 145));
        using var brushLine = new Pen(Color.FromArgb(238, 240, 244), 1);

        Color[] dotColors =
        {
            Color.FromArgb(118, 92, 232),
            Color.FromArgb(46, 174, 118),
            Color.FromArgb(245, 158, 11),
            Color.FromArgb(59, 130, 246),
            Color.FromArgb(236, 72, 153),
        };

        int y = 12;
        int group = 1;
        while (y < totalContentH - 80)
        {
            // Group header bar (like "3 / 6 个词")
            using (var bg = new SolidBrush(Color.FromArgb(248, 249, 252)))
                g.FillRectangle(bg, leftBorder + 10, y, width - leftBorder - rightScrollbar - 20, 32);
            using (var dot = new SolidBrush(dotColors[group % dotColors.Length]))
                g.FillEllipse(dot, leftBorder + 20, y + 10, 12, 12);
            g.DrawString($"{group}", fontHeader, brushText, leftBorder + 40, y + 5);
            g.DrawString($"{(group % 5) + 3} 个词", fontSmall, brushMuted, leftBorder + 70, y + 8);
            g.DrawString("≡  ✎  ×", fontSmall, brushMuted, width - rightScrollbar - 82, y + 8);
            y += 40;

            int items = 4 + (group % 3);
            for (int i = 0; i < items && y < totalContentH - 50; i++)
            {
                string label = (i % 3) switch
                {
                    0 => $"{i + 1}   高亮词条 #{group}-{i}",
                    1 => $"高亮   keyword_{group}_{i} 标记",
                    _ => $"{i + 1}   文本摘录示例 {group * 17 + i}"
                };
                using (var dot = new SolidBrush(dotColors[(group + i) % dotColors.Length]))
                    g.FillEllipse(dot, leftBorder + 24, y + 10, 8, 8);
                g.DrawString(label, fontRow, brushText, leftBorder + 42, y + 4);
                g.DrawLine(brushLine, leftBorder + 18, y + 36, width - rightScrollbar - 18, y + 36);
                y += 44;
            }
            y += 10;
            group++;
        }
        return bmp;
    }

    private static Bitmap CaptureIssue127Viewport(
        Bitmap content,
        int scrollY,
        int viewW,
        int viewH,
        int headerH,
        int footerH,
        int leftBorder,
        int rightScrollbar)
    {
        var frame = new Bitmap(viewW, viewH, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(frame);
        g.Clear(Color.FromArgb(245, 246, 250));

        // 1. Scrollable middle content
        int bodyH = viewH - headerH - footerH;
        g.DrawImage(content,
            new Rectangle(leftBorder, headerH, viewW - leftBorder - rightScrollbar, bodyH),
            new Rectangle(leftBorder, scrollY, viewW - leftBorder - rightScrollbar, bodyH),
            GraphicsUnit.Pixel);

        // 2. Fixed top header (~134px: purple bar + button row + search box)
        using (var purple = new SolidBrush(Color.FromArgb(109, 86, 224)))
            g.FillRectangle(purple, leftBorder, 0, viewW - leftBorder, 48);
        using (var white = new SolidBrush(Color.White))
        using (var titleFont = new Font("Segoe UI", 12, FontStyle.Bold))
            g.DrawString("文本高亮插件", titleFont, white, leftBorder + 16, 13);
        using (var headerBg = new SolidBrush(Color.FromArgb(250, 250, 253)))
            g.FillRectangle(headerBg, leftBorder, 48, viewW - leftBorder, headerH - 48);
        using (var btnPen = new Pen(Color.FromArgb(220, 224, 232)))
        using (var btnFont = new Font("Segoe UI", 8.5f))
        using (var btnText = new SolidBrush(Color.FromArgb(60, 64, 72)))
        {
            for (int b = 0; b < 4; b++)
            {
                int bx = leftBorder + 14 + b * 92;
                g.DrawRectangle(btnPen, bx, 58, 84, 28);
                g.DrawString($"操作{b + 1}", btnFont, btnText, bx + 20, 64);
            }
            // Search box near bottom of fixed header (around y=96..126)
            g.FillRectangle(Brushes.White, leftBorder + 14, 96, viewW - leftBorder - 28, 30);
            g.DrawRectangle(btnPen, leftBorder + 14, 96, viewW - leftBorder - 28, 30);
            g.DrawString("搜索高亮词...", btnFont, Brushes.Gray, leftBorder + 26, 104);
            g.DrawLine(btnPen, leftBorder, headerH - 1, viewW, headerH - 1);
        }

        // 3. Fixed bottom tab bar (~55px)
        using (var footBg = new SolidBrush(Color.FromArgb(248, 249, 252)))
            g.FillRectangle(footBg, leftBorder, viewH - footerH, viewW - leftBorder, footerH);
        using (var sep = new Pen(Color.FromArgb(222, 226, 234)))
            g.DrawLine(sep, leftBorder, viewH - footerH, viewW, viewH - footerH);
        using (var tabFont = new Font("Segoe UI", 9f))
            for (int t = 0; t < 3; t++)
                g.DrawString($"标签{t + 1}", tabFont, Brushes.DimGray, leftBorder + 42 + t * 124, viewH - footerH + 18);

        // 4. Static left host-page border with purple "20" badge
        using (var hostBg = new SolidBrush(Color.FromArgb(232, 235, 241)))
            g.FillRectangle(hostBg, 0, 0, leftBorder, viewH);
        using (var badge = new SolidBrush(Color.FromArgb(118, 92, 232)))
        using (var badgeFont = new Font("Segoe UI", 6.5f, FontStyle.Bold))
        {
            g.FillRectangle(badge, 0, 260, leftBorder - 1, 20);
            g.DrawString("20", badgeFont, Brushes.White, 0, 264);
        }

        // 5. Moving right vertical scrollbar
        int trackX = viewW - rightScrollbar;
        using (var trackBg = new SolidBrush(Color.FromArgb(242, 243, 246)))
            g.FillRectangle(trackBg, trackX, headerH, rightScrollbar, bodyH);
        int maxScroll = Math.Max(1, content.Height - bodyH);
        int thumbH = Math.Max(28, (int)Math.Round(bodyH * (bodyH / (double)content.Height)));
        int thumbY = headerH + (int)Math.Round((bodyH - thumbH) * (scrollY / (double)maxScroll));
        using (var thumb = new SolidBrush(Color.FromArgb(160, 165, 178)))
            g.FillRectangle(thumb, trackX + 2, thumbY, rightScrollbar - 4, thumbH);

        return frame;
    }

    private static Bitmap RenderChatContent(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(240, 242, 245));

        using var font = new Font("Segoe UI", 9.5f);
        using var smallFont = new Font("Segoe UI", 7.5f);
        string[] lines =
        {
            "收到，我这边检查一下拼接逻辑",
            "刚才滚动的时候出现了一点重复",
            "白底列表确实更容易把 MAD 稀释掉",
            "这次加了画布尾部像素级重对齐门禁",
            "还有边缘梯度加权，信噪比提升很多",
            "悬浮窗左右的静态边框也自动屏蔽了",
            "看起来效果很稳，再多滚几屏试试看",
            "OK 没问题，跑完基准测试发数据给你",
        };

        int y = 16;
        int idx = 0;
        while (y < height - 60)
        {
            bool right = (idx % 2) == 1;
            int bw = 200 + (idx * 37) % 140;
            int bh = 42;
            int bx = right ? width - 56 - bw : 56;
            Color bubbleColor = right ? Color.FromArgb(149, 236, 105) : Color.White;
            Color avatarColor = right ? Color.FromArgb(59, 130, 246) : Color.FromArgb(236, 72, 153);
            int ax = right ? width - 44 : 12;

            using (var av = new SolidBrush(avatarColor))
                g.FillEllipse(av, ax, y, 32, 32);
            using (var bb = new SolidBrush(bubbleColor))
                g.FillRectangle(bb, bx, y, bw, bh);
            g.DrawString(lines[idx % lines.Length], font, Brushes.Black, bx + 10, y + 6);
            g.DrawString($"18:{idx % 60:D2} #{idx}", smallFont, Brushes.Gray, bx + 10, y + 25);

            y += 58;
            idx++;
        }
        return bmp;
    }

    private static Bitmap RenderGradientContent(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, width, height),
            Color.FromArgb(242, 246, 255), Color.FromArgb(215, 226, 248), LinearGradientMode.Vertical))
        {
            g.FillRectangle(brush, 0, 0, width, height);
        }
        using var font = new Font("Segoe UI", 11);
        for (int y = 40, i = 1; y < height - 40; y += 110, i++)
        {
            g.DrawString($"Section {i}: Soft gradient document paragraph line", font, Brushes.DarkSlateGray, 30, y);
        }
        return bmp;
    }

    private static Bitmap RenderHorizontalTable(int width, int height, int leftFixed, int rightFixed)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        using var font = new Font("Segoe UI", 9.5f);
        using var headerBg = new SolidBrush(Color.FromArgb(236, 240, 248));
        using var pen = new Pen(Color.FromArgb(210, 216, 228));
        g.FillRectangle(headerBg, 0, 0, width, 44);
        int colW = 120;
        for (int x = leftFixed, col = 1; x < width - rightFixed; x += colW, col++)
        {
            g.DrawLine(pen, x, 0, x, height);
            g.DrawString($"COL-{col:D2}", font, Brushes.Black, x + 16, 12);
            for (int row = 0; row < 8; row++)
            {
                int y = 48 + row * 44;
                g.DrawLine(pen, x, y, x + colW, y);
                g.DrawString($"R{row}C{col}={col * 13 + row}", font, Brushes.DimGray, x + 12, y + 12);
            }
        }
        return bmp;
    }

    // ---------- Pipeline Simulation Harness ----------

    private sealed class HarnessResult
    {
        public required Bitmap Composed { get; init; }
        public int FixedTop { get; init; }
        public int FixedBottom { get; init; }
        public ImageStitcher.CrossAxisMask? CrossMask { get; init; }
        public int AcceptedFrames { get; init; }
        public int RejectedFrames { get; init; }
        public int RefinedShifts { get; init; }
    }

    private static HarnessResult RunVerticalPipeline(
        IReadOnlyList<Bitmap> frames,
        int maxFixedPx = 240,
        bool detectFixedLayers = true,
        bool detectCrossMask = true)
    {
        int fixedTop = 0, fixedBottom = 0;
        Bitmap? topBmp = null, botBmp = null;
        ImageStitcher.CrossAxisMask? crossMask = null;
        int maskUpdates = 0;
        bool scrollbarChecked = false;
        int scrollbarCutEnd = 0;
        int accepted = 0, rejected = 0, refined = 0;

        var strips = new List<StitchedStrip>();
        Bitmap prevFull = frames[0];
        strips.Add(new StitchedStrip((Bitmap)prevFull.Clone(), 0, prevFull.Width, prevFull.Height, 0, ScrollAxis.Vertical));
        int totalH = prevFull.Height;
        int canvasTop = 0;
        int canvasBottom = totalH;
        int curViewportY = 0;
        int lastDir = 0;
        int lastDelta = 0;

        for (int i = 1; i < frames.Count; i++)
        {
            Bitmap curFull = frames[i];
            using Bitmap prevWork = CropMiddle(prevFull, fixedTop, fixedBottom);
            using Bitmap curWork = CropMiddle(curFull, fixedTop, fixedBottom);

            if (detectCrossMask && maskUpdates < 4)
            {
                var det = ImageStitcher.DetectActiveCrossBand(
                    prevWork, curWork, ScrollAxis.Vertical,
                    fixedTop == 0 ? 40 : 0, fixedBottom == 0 ? 40 : 0);
                if (det.IsValid && det.Length < curWork.Width)
                {
                    int ns = crossMask.HasValue ? Math.Min(crossMask.Value.Start, det.Start) : det.Start;
                    int ne = crossMask.HasValue ? Math.Max(crossMask.Value.End, det.End) : det.End;
                    if (scrollbarCutEnd > 0 && ne > scrollbarCutEnd) ne = scrollbarCutEnd;
                    if (ne - ns >= 8) crossMask = new ImageStitcher.CrossAxisMask(ns, ne);
                }
            }

            int viewport = curWork.Height;
            int window = Math.Clamp(viewport / 2, 160, 480);
            AxisDirection? dirHint = lastDir < 0 ? AxisDirection.Leading : lastDir > 0 ? AxisDirection.Trailing : null;

            ScrollEstimate est = ImageStitcher.EstimateFastPath(prevWork, curWork, ScrollAxis.Vertical, window, dirHint, crossMask);
            if (!est.IsReliable)
                est = ImageStitcher.EstimateWidePath(prevWork, curWork, ScrollAxis.Vertical, Math.Max(window, Math.Min(viewport - 64, 480)), dirHint, crossMask, out _, out _);
            if (!est.IsReliable && lastDelta > 0 && lastDir != 0)
                est = ImageStitcher.EstimateByDeltaHint(prevWork, curWork, ScrollAxis.Vertical, lastDelta * lastDir, 24, 18.0, crossMask);
            if (!est.IsReliable && dirHint != null)
                est = ImageStitcher.EstimateByDirection(prevWork, curWork, ScrollAxis.Vertical, lastDir, 18.0, 0, 1, crossMask);
            if (!est.IsReliable)
                est = ImageStitcher.Estimate(prevWork, curWork, ScrollAxis.Vertical, null, Math.Clamp((int)Math.Round(viewport * 0.60), 320, 480));

            if (!est.IsReliable || est.ViewportDeltaAlong == 0)
            {
                rejected++;
                continue;
            }

            int signedDelta = est.ViewportDeltaAlong;
            int delta = Math.Abs(signedDelta);
            bool dirUp = signedDelta < 0;

            if (detectFixedLayers && fixedTop == 0 && fixedBottom == 0 && delta >= 8)
            {
                ImageStitcher.DetectStaticBoundsForPair(prevWork, curWork, ScrollAxis.Vertical, out int dTop, out int dBot, crossMask);
                if (dTop >= 8 || dBot >= 8)
                {
                    int maxLayer = Math.Min(maxFixedPx, (int)Math.Round(prevFull.Height * 0.38));
                    int topH = Math.Clamp(dTop >= 8 ? dTop : 0, 0, maxLayer);
                    int botH = Math.Clamp(dBot >= 8 ? dBot : 0, 0, maxLayer);
                    int midH = prevFull.Height - topH - botH;
                    if (midH >= Math.Max(80, (int)Math.Round(prevFull.Height * 0.48)))
                    {
                        if (topH > 0) topBmp = prevFull.Clone(new Rectangle(0, 0, prevFull.Width, topH), PixelFormat.Format32bppRgb);
                        if (botH > 0) botBmp = prevFull.Clone(new Rectangle(0, prevFull.Height - botH, prevFull.Width, botH), PixelFormat.Format32bppRgb);
                        Bitmap midBmp = prevFull.Clone(new Rectangle(0, topH, prevFull.Width, midH), PixelFormat.Format32bppRgb);
                        foreach (var s in strips) s.Dispose();
                        strips.Clear();
                        strips.Add(new StitchedStrip(midBmp, 0, midBmp.Width, midBmp.Height, 0, ScrollAxis.Vertical));
                        fixedTop = topH;
                        fixedBottom = botH;
                        totalH = midH;
                        canvasTop = 0;
                        canvasBottom = midH;
                        curViewportY = 0;

                        using Bitmap nextMid = CropMiddle(curFull, fixedTop, fixedBottom);
                        int newVp = dirUp ? -delta : delta;
                        ApplyVertical(strips, nextMid, ref totalH, ref canvasTop, ref canvasBottom, ref curViewportY, newVp, dirUp, crossMask, ref refined, out int appDelta);
                        if (appDelta > 0)
                        {
                            lastDir = dirUp ? -1 : 1;
                            lastDelta = appDelta;
                            accepted++;
                        }
                        prevFull = curFull;
                        continue;
                    }
                }
            }

            if (detectCrossMask && !scrollbarChecked && delta >= 24)
            {
                var baseMask = crossMask ?? ImageStitcher.CrossAxisMask.Full(curWork.Width);
                var refMask = ImageStitcher.RefineCrossMaskExcludeScrollbar(
                    prevWork, curWork, ScrollAxis.Vertical, signedDelta, baseMask);
                if (refMask.IsValid && refMask.End < baseMask.End)
                {
                    crossMask = refMask;
                    scrollbarCutEnd = refMask.End;
                }
                scrollbarChecked = true;
            }

            int nextViewportY = dirUp ? curViewportY - delta : curViewportY + delta;
            if (ApplyVertical(strips, curWork, ref totalH, ref canvasTop, ref canvasBottom, ref curViewportY, nextViewportY, dirUp, crossMask, ref refined, out int appliedDelta))
            {
                if (detectCrossMask && maskUpdates < 4) maskUpdates++;
                lastDir = dirUp ? -1 : 1;
                lastDelta = appliedDelta > 0 ? appliedDelta : delta;
                accepted++;
                prevFull = curFull;
            }
            else if (nextViewportY >= canvasTop && nextViewportY + curWork.Height <= canvasBottom)
            {
                curViewportY = nextViewportY;
                lastDir = dirUp ? -1 : 1;
                lastDelta = delta;
                accepted++;
                prevFull = curFull;
            }
            else
            {
                rejected++;
            }
        }

        Bitmap composed = LongScrollComposer.Compose(strips, totalH, topBmp, botBmp);
        foreach (var s in strips) s.Dispose();
        topBmp?.Dispose();
        botBmp?.Dispose();
        return new HarnessResult
        {
            Composed = composed,
            FixedTop = fixedTop,
            FixedBottom = fixedBottom,
            CrossMask = crossMask,
            AcceptedFrames = accepted,
            RejectedFrames = rejected,
            RefinedShifts = refined,
        };
    }

    private static bool ApplyVertical(
        List<StitchedStrip> strips,
        Bitmap curBmp,
        ref int totalH,
        ref int canvasTop,
        ref int canvasBottom,
        ref int curViewportY,
        int newViewportY,
        bool dirUp,
        ImageStitcher.CrossAxisMask? crossMask,
        ref int refinedCount,
        out int appliedDelta)
    {
        appliedDelta = 0;
        int viewH = curBmp.Height;
        int topOv = canvasTop - newViewportY;
        int botOv = (newViewportY + viewH) - canvasBottom;

        if (topOv > 0)
        {
            var seam = LongScrollSeamSelector.RefineAndSelectSeam(
                strips, curBmp, totalH, topOv, 20000, isTopAppend: true, 0, 0, crossMask);
            if (!seam.Accepted) return false;
            if (seam.ShiftApplied != 0) refinedCount++;
            int addH = seam.AdjustedOverflow;
            int cropH = seam.CutPosition;
            Bitmap stripBmp = curBmp.Clone(new Rectangle(0, 0, curBmp.Width, cropH), PixelFormat.Format32bppRgb);
            foreach (var s in strips) s.OffsetY(addH);
            strips.Add(new StitchedStrip(stripBmp, 0, curBmp.Width, cropH, 0, ScrollAxis.Vertical));
            totalH += addH;
            canvasTop -= addH;
            appliedDelta = Math.Abs((canvasTop) - curViewportY);
            curViewportY = canvasTop;
            return true;
        }
        if (botOv > 0)
        {
            var seam = LongScrollSeamSelector.RefineAndSelectSeam(
                strips, curBmp, totalH, botOv, 20000, isTopAppend: false, 0, 0, crossMask);
            if (!seam.Accepted) return false;
            if (seam.ShiftApplied != 0) refinedCount++;
            int addH = seam.AdjustedOverflow;
            int cropY = seam.CutPosition;
            int cropH = viewH - cropY;
            int overlayH = cropH - addH;
            Bitmap stripBmp = curBmp.Clone(new Rectangle(0, cropY, curBmp.Width, cropH), PixelFormat.Format32bppRgb);
            strips.Add(new StitchedStrip(stripBmp, totalH - overlayH, curBmp.Width, cropH, overlayH, ScrollAxis.Vertical));
            totalH += addH;
            canvasBottom += addH;
            int vp = canvasBottom - viewH;
            appliedDelta = Math.Abs(vp - curViewportY);
            curViewportY = vp;
            return true;
        }
        return false;
    }

    private static Bitmap CropMiddle(Bitmap full, int top, int bottom)
    {
        if (top <= 0 && bottom <= 0) return (Bitmap)full.Clone();
        return full.Clone(new Rectangle(0, top, full.Width, full.Height - top - bottom), PixelFormat.Format32bppRgb);
    }

    private static unsafe (double meanDiff, double edgeMismatch) CompareRegion(
        Bitmap actual, Bitmap expected, int xStart, int xEnd, int yActualStart, int yExpStart, int height)
    {
        BitmapData ad = actual.LockBits(new Rectangle(0, 0, actual.Width, actual.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        BitmapData ed = expected.LockBits(new Rectangle(0, 0, expected.Width, expected.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            long sum = 0, cnt = 0, edgeCnt = 0, edgeMis = 0;
            for (int y = 0; y < height; y++)
            {
                byte* ar = (byte*)ad.Scan0 + (yActualStart + y) * ad.Stride;
                byte* er = (byte*)ed.Scan0 + (yExpStart + y) * ed.Stride;
                for (int x = xStart; x < xEnd; x++)
                {
                    byte* a = ar + x * 4;
                    byte* e = er + x * 4;
                    int d = Math.Max(Math.Abs(a[0] - e[0]), Math.Max(Math.Abs(a[1] - e[1]), Math.Abs(a[2] - e[2])));
                    sum += d;
                    cnt++;
                    if (x > xStart)
                    {
                        byte* ep = e - 4;
                        int g = Math.Max(Math.Abs(e[0] - ep[0]), Math.Max(Math.Abs(e[1] - ep[1]), Math.Abs(e[2] - ep[2])));
                        if (g >= 20) { edgeCnt++; if (d > 28) edgeMis++; }
                    }
                }
            }
            return (sum / (double)Math.Max(1, cnt), edgeCnt > 0 ? edgeMis / (double)edgeCnt : 0.0);
        }
        finally { actual.UnlockBits(ad); expected.UnlockBits(ed); }
    }

    // ---------- 7 Scenarios ----------

    private static void Scenario1_Issue127()
    {
        const int W = 414, ViewH = 560, HeaderH = 134, FooterH = 55, LeftBorder = 14, Scrollbar = 12;
        const int ContentH = 2600;
        using var content = RenderIssue127Content(W, ContentH, LeftBorder, Scrollbar);
        int bodyH = ViewH - HeaderH - FooterH;
        int[] steps = { 12, 38, 65, 7, 84, 19, 110, 42, 16, 73, 95, 28, 11, 58, 88, 34, 9, 64, 102, 47, 23, 81, 55, 18, 92, 61, 44, 77, 36, 52 };

        var frames = new List<Bitmap>();
        int scrollY = 0;
        frames.Add(CaptureIssue127Viewport(content, scrollY, W, ViewH, HeaderH, FooterH, LeftBorder, Scrollbar));
        foreach (int st in steps)
        {
            if (scrollY + st > ContentH - bodyH) break;
            scrollY += st;
            frames.Add(CaptureIssue127Viewport(content, scrollY, W, ViewH, HeaderH, FooterH, LeftBorder, Scrollbar));
        }

        int expectedBodyH = bodyH + scrollY;
        try
        {
            var res = RunVerticalPipeline(frames);
            Console.WriteLine($"       fixed={res.FixedTop}/{res.FixedBottom} (exp {HeaderH}/{FooterH}), mask={res.CrossMask}, accepted={res.AcceptedFrames}, rejected={res.RejectedFrames}, refined={res.RefinedShifts}");
            int actualBodyH = res.Composed.Height - res.FixedTop - res.FixedBottom;
            Console.WriteLine($"       height actual={actualBodyH} exp={expectedBodyH} total={res.Composed.Height}");
            Assert(res.CrossMask.HasValue && res.CrossMask.Value.Start >= LeftBorder - 1 && res.CrossMask.Value.End <= W - Scrollbar + 2,
                $"Cross mask did not exclude left border/scrollbar: {res.CrossMask}");
            Assert(res.FixedTop >= HeaderH - 4 && res.FixedTop <= HeaderH + 4,
                $"Fixed header mismatch: got {res.FixedTop}, expected ~{HeaderH}");
            Assert(res.FixedBottom >= FooterH - 4 && res.FixedBottom <= FooterH + 4,
                $"Fixed footer mismatch: got {res.FixedBottom}, expected ~{FooterH}");
            Assert(Math.Abs(actualBodyH - expectedBodyH) <= 2,
                $"Height mismatch: got {actualBodyH}, expected {expectedBodyH}");

            int cmpH = Math.Min(actualBodyH, expectedBodyH);
            int expOffset = Math.Max(0, res.FixedTop - HeaderH);
            cmpH = Math.Min(cmpH, content.Height - expOffset);
            var (mean, edgeMis) = CompareRegion(res.Composed, content, LeftBorder, W - Scrollbar, res.FixedTop, expOffset, cmpH);
            Console.WriteLine($"       pixel meanDiff={mean:F3}, edgeMismatch={edgeMis:P3}");
            Assert(mean < 2.0 && edgeMis < 0.02, $"Quality mismatch: mean={mean:F3}, edgeMis={edgeMis:P3}");
            res.Composed.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static void Scenario2_ChatBubbles()
    {
        const int W = 480, H = 2400, ViewH = 600;
        using var content = RenderChatContent(W, H);
        int[] steps = { 35, 58, 72, 24, 116, 48, 86, 58, 29, 94, 62, 118, 41, 77, 58, 102, 66, 83, 58, 47, 90, 55 };
        var frames = new List<Bitmap>();
        int y = 0;
        frames.Add(content.Clone(new Rectangle(0, y, W, ViewH), PixelFormat.Format32bppRgb));
        foreach (int st in steps)
        {
            if (y + st > H - ViewH) break;
            y += st;
            frames.Add(content.Clone(new Rectangle(0, y, W, ViewH), PixelFormat.Format32bppRgb));
        }
        int expectedH = ViewH + y;
        try
        {
            var res = RunVerticalPipeline(frames, detectFixedLayers: false, detectCrossMask: false);
            Console.WriteLine($"       height actual={res.Composed.Height} exp={expectedH} accepted={res.AcceptedFrames} rejected={res.RejectedFrames} refined={res.RefinedShifts}");
            Assert(Math.Abs(res.Composed.Height - expectedH) <= 2, $"Height mismatch: {res.Composed.Height} vs {expectedH}");
            var (mean, edgeMis) = CompareRegion(res.Composed, content, 0, W, 0, 0, Math.Min(res.Composed.Height, expectedH));
            Console.WriteLine($"       pixel meanDiff={mean:F3}, edgeMismatch={edgeMis:P3}");
            Assert(mean < 2.0 && edgeMis < 0.02, $"Chat bubble mismatch: mean={mean:F3}, edgeMis={edgeMis:P3}");
            res.Composed.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static void Scenario3_SmoothScrollCursor()
    {
        const int W = 480, H = 1800, ViewH = 560;
        using var content = RenderIssue127Content(W, H, 0, 0);
        int[] steps = { 5, 11, 22, 37, 48, 33, 18, 8, 12, 26, 44, 52, 38, 19, 7, 15, 29, 41, 35, 20, 9, 14, 31, 46, 28, 13, 6, 17, 34, 42, 24, 10 };
        var frames = new List<Bitmap>();
        int y = 0;
        for (int i = 0; i <= steps.Length; i++)
        {
            if (i > 0)
            {
                if (y + steps[i - 1] > H - ViewH) break;
                y += steps[i - 1];
            }
            var f = content.Clone(new Rectangle(0, y, W, ViewH), PixelFormat.Format32bppRgb);
            if (i % 2 == 0)
            {
                using var g = Graphics.FromImage(f);
                g.FillRectangle(Brushes.Black, 200, 120, 2, 18); // blinking cursor
            }
            frames.Add(f);
        }
        int expectedH = ViewH + y;
        try
        {
            var res = RunVerticalPipeline(frames, detectFixedLayers: false, detectCrossMask: false);
            Console.WriteLine($"       height actual={res.Composed.Height} exp={expectedH} accepted={res.AcceptedFrames} rejected={res.RejectedFrames}");
            Assert(Math.Abs(res.Composed.Height - expectedH) <= 2, $"Height mismatch: {res.Composed.Height} vs {expectedH}");
            res.Composed.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static void Scenario4_UpwardAndReverse()
    {
        const int W = 480, H = 2000, ViewH = 560;
        using var content = RenderIssue127Content(W, H, 0, 0);
        int[] positions = { 700, 650, 590, 520, 440, 380, 300, 380, 480, 600, 740, 820, 900, 980 };
        var frames = positions.Select(p => content.Clone(new Rectangle(0, p, W, ViewH), PixelFormat.Format32bppRgb)).ToList();
        int expectedTop = 300;
        int expectedBottom = 980 + ViewH;
        int expectedH = expectedBottom - expectedTop;
        try
        {
            var res = RunVerticalPipeline(frames, detectFixedLayers: false, detectCrossMask: false);
            Console.WriteLine($"       height actual={res.Composed.Height} exp={expectedH} accepted={res.AcceptedFrames} rejected={res.RejectedFrames}");
            Assert(Math.Abs(res.Composed.Height - expectedH) <= 2, $"Height mismatch: {res.Composed.Height} vs {expectedH}");
            var (mean, edgeMis) = CompareRegion(res.Composed, content, 0, W, 0, expectedTop, Math.Min(res.Composed.Height, expectedH));
            Console.WriteLine($"       pixel meanDiff={mean:F3}, edgeMismatch={edgeMis:P3}");
            Assert(mean < 2.0 && edgeMis < 0.02, $"Upward/reverse mismatch: mean={mean:F3}, edgeMis={edgeMis:P3}");
            res.Composed.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static void Scenario5_LowTextureGradient()
    {
        const int W = 480, H = 1600, ViewH = 520;
        using var content = RenderGradientContent(W, H);
        int[] steps = { 60, 75, 50, 90, 65, 80, 55, 70, 60 };
        var frames = new List<Bitmap>();
        int y = 0;
        frames.Add(content.Clone(new Rectangle(0, y, W, ViewH), PixelFormat.Format32bppRgb));
        foreach (int st in steps)
        {
            if (y + st > H - ViewH) break;
            y += st;
            frames.Add(content.Clone(new Rectangle(0, y, W, ViewH), PixelFormat.Format32bppRgb));
        }
        int expectedH = ViewH + y;
        try
        {
            var res = RunVerticalPipeline(frames, detectFixedLayers: false, detectCrossMask: false);
            Console.WriteLine($"       height actual={res.Composed.Height} exp={expectedH} accepted={res.AcceptedFrames} rejected={res.RejectedFrames}");
            Assert(Math.Abs(res.Composed.Height - expectedH) <= 4, $"Height mismatch: {res.Composed.Height} vs {expectedH}");
            res.Composed.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static void Scenario6_HorizontalTable()
    {
        const int W = 2400, H = 420, ViewW = 640;
        using var table = RenderHorizontalTable(W, H, 0, 0);
        int[] steps = { 90, 120, 75, 140, 110, 85, 130, 95 };
        var frames = new List<Bitmap>();
        int x = 0;
        frames.Add(table.Clone(new Rectangle(x, 0, ViewW, H), PixelFormat.Format32bppRgb));
        foreach (int st in steps)
        {
            if (x + st > W - ViewW) break;
            x += st;
            frames.Add(table.Clone(new Rectangle(x, 0, ViewW, H), PixelFormat.Format32bppRgb));
        }
        try
        {
            int curX = 0;
            int totalW = ViewW;
            var strips = new List<StitchedStrip> { new((Bitmap)frames[0].Clone(), 0, H, ViewW, 0, ScrollAxis.Horizontal) };
            for (int i = 1; i < frames.Count; i++)
            {
                var est = ImageStitcher.EstimateFastPath(frames[i - 1], frames[i], ScrollAxis.Horizontal, 240, AxisDirection.Trailing);
                if (!est.IsReliable)
                    est = ImageStitcher.EstimateWidePath(frames[i - 1], frames[i], ScrollAxis.Horizontal, 320, AxisDirection.Trailing, out _, out _);
                Assert(est.IsReliable && est.ViewportDeltaAlong > 0, $"Horizontal frame {i} failed: {est.Reason}");
                int addW = est.ViewportDeltaAlong;
                Bitmap stripBmp = frames[i].Clone(new Rectangle(ViewW - addW, 0, addW, H), PixelFormat.Format32bppRgb);
                strips.Add(new StitchedStrip(stripBmp, totalW, H, addW, 0, ScrollAxis.Horizontal));
                totalW += addW;
                curX += addW;
            }
            int expectedW = ViewW + x;
            Console.WriteLine($"       width actual={totalW} exp={expectedW}");
            Assert(Math.Abs(totalW - expectedW) <= 2, $"Horizontal width mismatch: {totalW} vs {expectedW}");
            using var composed = LongScrollComposer.Compose(strips, totalW, null, null, ScrollAxis.Horizontal);
            foreach (var s in strips) s.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static void Scenario7_MisalignmentStress()
    {
        const int W = 414, ViewH = 371;
        using var content = RenderIssue127Content(W, 1200, 0, 0);
        using var baseBmp = content.Clone(new Rectangle(0, 0, W, ViewH), PixelFormat.Format32bppRgb);
        int trueOverflow = 58;
        using var nextBmp = content.Clone(new Rectangle(0, trueOverflow, W, ViewH), PixelFormat.Format32bppRgb);
        var strips = new List<StitchedStrip> { new(baseBmp, 0, W, ViewH, 0, ScrollAxis.Vertical) };

        int[] perturbations = { 7, -6, 11 };
        foreach (int p in perturbations)
        {
            var r = LongScrollSeamSelector.RefineAndSelectSeam(
                strips, nextBmp, ViewH, trueOverflow + p, 20000, isTopAppend: false, 0, 0);
            Console.WriteLine($"       perturb={p:+0;-0}: accepted={r.Accepted}, adjusted={r.AdjustedOverflow} (true={trueOverflow}), shift={r.ShiftApplied}, diag={r.Diagnostics}");
            Assert(r.Accepted, $"Perturbation {p} should have been rescued");
            Assert(r.AdjustedOverflow == trueOverflow, $"Perturbation {p} adjusted to {r.AdjustedOverflow}, expected {trueOverflow}");
        }

        // Large corruption (+35px) outside search window must be REJECTED
        var bad = LongScrollSeamSelector.RefineAndSelectSeam(
            strips, nextBmp, ViewH, trueOverflow + 35, 20000, isTopAppend: false, 0, 0);
        Console.WriteLine($"       perturb=+35: accepted={bad.Accepted}, diag={bad.Diagnostics}");
        Assert(!bad.Accepted, "Perturbation +35px MUST be rejected by canvas-tail hard gate!");
    }

    private static Bitmap RenderQqChatContent(int width, int height, out Rectangle bigGifRect, out Rectangle emojiRect)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.FromArgb(241, 241, 243));

        using var font = new Font("Segoe UI", 10f);
        using var smallFont = new Font("Segoe UI", 8f);
        using var badgeFont = new Font("Segoe UI", 7f, FontStyle.Bold);
        using var darkBrush = new SolidBrush(Color.FromArgb(28, 30, 36));
        using var mutedBrush = new SolidBrush(Color.FromArgb(132, 136, 144));
        using var blueBubble = new SolidBrush(Color.FromArgb(204, 232, 255));

        bigGifRect = new Rectangle(width - 236, 780, 180, 220);
        emojiRect = new Rectangle(62, 620, 44, 44);

        string[] msgs =
        {
            "这一看就不是我的截图，太离谱了",
            "刚才滚动的时候遇到动图跟悬浮按钮",
            "上面固定栏和下面工具栏都要稳住",
            "中间还有个 3 条新消息的悬浮胶囊",
            "如果全局算边缘误差就会被 GIF 拖垮",
            "改成分块共识以后局部动画不影响对齐",
            "再多几条正常消息测试长距离拼接精度",
            "聊天记录里的引用卡片也能保持像素级贴合",
        };

        int y = 24;
        int idx = 0;
        while (y < height - 80)
        {
            // Skip past big GIF zone
            if (y < bigGifRect.Bottom + 24 && y + 70 > bigGifRect.Top - 28)
            {
                // Draw header for GIF message right above it
                using var av = new SolidBrush(Color.FromArgb(59, 130, 246));
                g.FillEllipse(av, width - 48, bigGifRect.Top - 16, 36, 36);
                g.DrawString("LV100 命名之神 木星指引", smallFont, mutedBrush, width - 236, bigGifRect.Top - 20);
                // Place holder for GIF (replaced dynamically per frame)
                using var bg = new SolidBrush(Color.FromArgb(190, 180, 140));
                g.FillRectangle(bg, bigGifRect);
                y = bigGifRect.Bottom + 28;
                idx++;
                continue;
            }
            // Skip past animated emoji zone
            if (y < emojiRect.Bottom + 20 && y + 60 > emojiRect.Top - 24)
            {
                using var av = new SolidBrush(Color.FromArgb(156, 163, 175));
                g.FillEllipse(av, 14, emojiRect.Top - 12, 36, 36);
                g.DrawString("LV2 青铜 咕咕", smallFont, mutedBrush, 62, emojiRect.Top - 20);
                g.FillRectangle(Brushes.White, emojiRect);
                y = emojiRect.Bottom + 26;
                idx++;
                continue;
            }

            bool right = (idx % 2) == 0;
            int bw = 220 + (idx * 31) % 130;
            int bh = (idx % 3 == 0) ? 92 : 52;
            int bx = right ? width - 58 - bw : 62;
            int ax = right ? width - 46 : 14;

            using (var av = new SolidBrush(right ? Color.FromArgb(59, 130, 246) : Color.FromArgb(245, 158, 11)))
                g.FillEllipse(av, ax, y, 36, 36);
            using (var badge = new SolidBrush(right ? Color.FromArgb(255, 224, 194) : Color.FromArgb(186, 230, 253)))
                g.FillRectangle(badge, bx, y - 16, 78, 14);
            g.DrawString(right ? "LV100 命名之神" : "LV86 管理员", badgeFont, mutedBrush, bx + 4, y - 15);
            g.FillRectangle(right ? blueBubble : Brushes.White, bx, y, bw, bh);
            g.DrawString(msgs[idx % msgs.Length], font, darkBrush, new RectangleF(bx + 10, y + 8, bw - 20, bh - 12));
            if (bh > 60)
            {
                using var cardPen = new Pen(Color.FromArgb(180, 195, 220));
                g.FillRectangle(Brushes.White, bx + 12, y + 40, bw - 24, 40);
                g.DrawRectangle(cardPen, bx + 12, y + 40, bw - 24, 40);
                g.DrawString($"引用卡片 #{idx}: 30元/月", smallFont, darkBrush, bx + 20, y + 52);
            }

            y += bh + 38;
            idx++;
        }
        return bmp;
    }

    private static Bitmap CaptureQqViewport(
        Bitmap content,
        int scrollY,
        int frameIndex,
        int viewW,
        int viewH,
        int headerH,
        int footerH,
        Rectangle bigGifRect,
        Rectangle emojiRect)
    {
        var frame = new Bitmap(viewW, viewH, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(frame);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(241, 241, 243));

        int bodyH = viewH - headerH - footerH;
        g.DrawImage(content,
            new Rectangle(0, headerH, viewW, bodyH),
            new Rectangle(0, scrollY, viewW, bodyH),
            GraphicsUnit.Pixel);

        // Animated live-action GIF (drastic per-frame change inside body!)
        var gifOnScreen = new Rectangle(bigGifRect.X, headerH + (bigGifRect.Y - scrollY), bigGifRect.Width, bigGifRect.Height);
        if (gifOnScreen.Bottom > headerH && gifOnScreen.Top < headerH + bodyH)
        {
            var clipPrev = g.Clip;
            g.SetClip(new Rectangle(0, headerH, viewW, bodyH));
            var rng = new Random(1000 + frameIndex * 97);
            using (var bg = new SolidBrush(Color.FromArgb(rng.Next(40, 220), rng.Next(40, 220), rng.Next(40, 220))))
                g.FillRectangle(bg, gifOnScreen);
            for (int k = 0; k < 28; k++)
            {
                using var p = new Pen(Color.FromArgb(rng.Next(0, 255), rng.Next(0, 255), rng.Next(0, 255)), 4);
                g.DrawLine(p,
                    gifOnScreen.Left + rng.Next(gifOnScreen.Width),
                    gifOnScreen.Top + rng.Next(gifOnScreen.Height),
                    gifOnScreen.Left + rng.Next(gifOnScreen.Width),
                    gifOnScreen.Top + rng.Next(gifOnScreen.Height));
            }
            using (var mascot = new SolidBrush(Color.FromArgb(250, 204, 21)))
                g.FillEllipse(mascot,
                    gifOnScreen.Left + 20 + (frameIndex * 11) % 60,
                    gifOnScreen.Top + 20 + (frameIndex * 13) % 80,
                    72, 92);
            g.Clip = clipPrev;
        }

        // Animated small emoji
        var emojiOnScreen = new Rectangle(emojiRect.X, headerH + (emojiRect.Y - scrollY), emojiRect.Width, emojiRect.Height);
        if (emojiOnScreen.Bottom > headerH && emojiOnScreen.Top < headerH + bodyH)
        {
            var clipPrev = g.Clip;
            g.SetClip(new Rectangle(0, headerH, viewW, bodyH));
            using (var eBg = new SolidBrush((frameIndex % 2 == 0) ? Color.FromArgb(253, 224, 71) : Color.FromArgb(248, 113, 113)))
                g.FillEllipse(eBg, emojiOnScreen.X + 2, emojiOnScreen.Y + 2, emojiOnScreen.Width - 4, emojiOnScreen.Height - 4);
            using (var eye = new SolidBrush(Color.Black))
            {
                int dy = (frameIndex * 3) % 10;
                g.FillRectangle(eye, emojiOnScreen.X + 12, emojiOnScreen.Y + 12 + dy, 6, 4);
                g.FillRectangle(eye, emojiOnScreen.X + 26, emojiOnScreen.Y + 12 + dy, 6, 4);
            }
            g.Clip = clipPrev;
        }

        // Realistic floating "∨ 3" button: pure-white rounded pill on #F2F2F2 with faint shadow and 6px white top/bottom cap
        var pill = new Rectangle(viewW - 82, viewH - footerH - 52, 64, 34);
        using (var shadowBrush = new SolidBrush(Color.FromArgb(228, 229, 232)))
        using (var pillBrush = new SolidBrush(Color.White))
        using (var pillText = new SolidBrush(Color.FromArgb(56, 146, 240)))
        using (var pillFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
        using (var shadowPath = RoundedRect(new Rectangle(pill.X, pill.Y + 2, pill.Width, pill.Height), 17))
        using (var pillPath = RoundedRect(pill, 17))
        {
            g.FillPath(shadowBrush, shadowPath);
            g.FillPath(pillBrush, pillPath);
            g.DrawString("∨ 3", pillFont, pillText, pill.X + 16, pill.Y + 8);
        }

        // Fixed top bar (56px)
        using (var topBg = new SolidBrush(Color.FromArgb(248, 248, 250)))
            g.FillRectangle(topBg, 0, 0, viewW, headerH);
        using (var topLine = new Pen(Color.FromArgb(228, 230, 235)))
            g.DrawLine(topLine, 0, headerH - 1, viewW, headerH - 1);
        using (var titleFont = new Font("Segoe UI", 12f, FontStyle.Bold))
        using (var titleBrush = new SolidBrush(Color.FromArgb(24, 26, 32)))
        {
            g.DrawString("Quicker地球村 (104)", titleFont, titleBrush, 16, 16);
            using var iconFont = new Font("Segoe UI", 11f);
            g.DrawString("📞  📹  ⊞  +  •••", iconFont, titleBrush, viewW - 180, 16);
        }

        // Fixed bottom bar (48px)
        using (var botBg = new SolidBrush(Color.FromArgb(250, 250, 252)))
            g.FillRectangle(botBg, 0, viewH - footerH, viewW, footerH);
        using (var botLine = new Pen(Color.FromArgb(228, 230, 235)))
            g.DrawLine(botLine, 0, viewH - footerH, viewW, viewH - footerH);
        using (var iconFont = new Font("Segoe UI", 10.5f))
        using (var iconBrush = new SolidBrush(Color.FromArgb(64, 68, 76)))
            g.DrawString("☺   ✂   📁   🖼   ✉   🎤   ⌨   ⏱", iconFont, iconBrush, 18, viewH - footerH + 12);

        return frame;
    }

    private static void Scenario8_QqChatGifAndFloating()
    {
        const int W = 480, H = 3000, ViewH = 860, HeaderH = 56, FooterH = 48;
        using var content = RenderQqChatContent(W, H, out Rectangle bigGifRect, out Rectangle emojiRect);
        int bodyH = ViewH - HeaderH - FooterH;
        int[] steps = { 34, 58, 72, 46, 85, 29, 64, 91, 38, 52, 76, 44, 68, 82, 31, 55, 79, 48, 63, 94, 42, 66, 51, 74, 39, 61, 88, 45 };

        var frames = new List<Bitmap>();
        int scrollY = 0;
        frames.Add(CaptureQqViewport(content, scrollY, 0, W, ViewH, HeaderH, FooterH, bigGifRect, emojiRect));
        for (int i = 0; i < steps.Length; i++)
        {
            if (scrollY + steps[i] > H - bodyH) break;
            scrollY += steps[i];
            frames.Add(CaptureQqViewport(content, scrollY, i + 1, W, ViewH, HeaderH, FooterH, bigGifRect, emojiRect));
        }
        int expectedBodyH = bodyH + scrollY;
        try
        {
            var res = RunVerticalPipeline(frames);
            int actualBodyH = res.Composed.Height - res.FixedTop - res.FixedBottom;
            Console.WriteLine($"       fixed={res.FixedTop}/{res.FixedBottom} (exp {HeaderH}/{FooterH}), accepted={res.AcceptedFrames}, rejected={res.RejectedFrames}, refined={res.RefinedShifts}");
            Console.WriteLine($"       bodyH actual={actualBodyH} exp={expectedBodyH} total={res.Composed.Height}");
            Assert(res.FixedTop >= HeaderH - 4 && res.FixedTop <= HeaderH + 4,
                $"Fixed top mismatch: got {res.FixedTop}, exp ~{HeaderH}");
            Assert(res.FixedBottom >= FooterH - 4 && res.FixedBottom <= FooterH + 4,
                $"Fixed bottom mismatch: got {res.FixedBottom}, exp ~{FooterH}");
            Assert(res.RejectedFrames == 0 && res.AcceptedFrames >= 25,
                $"QQ chat stalled/rejected frames: accepted={res.AcceptedFrames}, rejected={res.RejectedFrames}");
            Assert(Math.Abs(actualBodyH - expectedBodyH) <= 2,
                $"QQ chat body height mismatch: {actualBodyH} vs {expectedBodyH}");

            // Check clean message band BELOW the big GIF and left of the floating button (x=0..380)
            int checkTop = bigGifRect.Bottom + 40;
            int checkH = Math.Min(actualBodyH, expectedBodyH) - checkTop - 80;
            if (checkH > 120)
            {
                int expOffset = Math.Max(0, res.FixedTop - HeaderH);
                var (mean, edgeMis) = CompareRegion(res.Composed, content, 0, W - 96, res.FixedTop + checkTop, checkTop + expOffset, checkH);
                Console.WriteLine($"       clean-band pixel meanDiff={mean:F3}, edgeMismatch={edgeMis:P3}");
                Assert(mean < 2.5 && edgeMis < 0.03, $"Clean chat band mismatch: mean={mean:F3}, edgeMis={edgeMis:P3}");
            }

            // Strict zero-sliver check on right-edge floater path above the final frame (excluding the big GIF range)
            int expOff = Math.Max(0, res.FixedTop - HeaderH);
            int aboveGifH = Math.Min(bigGifRect.Top - 30, scrollY - 60);
            if (aboveGifH > 120)
            {
                var (rMean1, rEdge1) = CompareRegion(res.Composed, content, W - 90, W - 10, res.FixedTop, expOff, aboveGifH);
                Console.WriteLine($"       floater-path (above GIF) meanDiff={rMean1:F3}, edgeMismatch={rEdge1:P3}");
                Assert(rMean1 < 0.5 && rEdge1 < 0.01, $"Floating pill ghost sliver detected above GIF: mean={rMean1:F3}, edgeMis={rEdge1:P3}");
            }
            int belowGifStart = bigGifRect.Bottom + 30;
            int belowGifH = (scrollY - 60) - belowGifStart;
            if (belowGifH > 120)
            {
                var (rMean2, rEdge2) = CompareRegion(res.Composed, content, W - 90, W - 10, res.FixedTop + belowGifStart, belowGifStart + expOff, belowGifH);
                Console.WriteLine($"       floater-path (below GIF) meanDiff={rMean2:F3}, edgeMismatch={rEdge2:P3}");
                Assert(rMean2 < 0.5 && rEdge2 < 0.01, $"Floating pill ghost sliver detected below GIF: mean={rMean2:F3}, edgeMis={rEdge2:P3}");
            }
            res.Composed.Dispose();
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ---------- Latency Benchmarks ----------

    private static void RunLatencyBenchmarks()
    {
        Console.WriteLine();
        Console.WriteLine("=== Latency Benchmark (Release) ===");
        BenchViewport("414x560 (Issue #127 popup)", 414, 560, 48);
        BenchViewport("1200x900 (Large desktop)", 1200, 900, 72);
    }

    private static void BenchViewport(string label, int w, int h, int delta)
    {
        const int Iterations = 60;
        using var content = RenderIssue127Content(w, h + delta + 400, 0, 0);
        using var prev = content.Clone(new Rectangle(0, 0, w, h), PixelFormat.Format32bppRgb);
        using var curr = content.Clone(new Rectangle(0, delta, w, h), PixelFormat.Format32bppRgb);
        var strips = new List<StitchedStrip> { new(prev, 0, w, h, 0, ScrollAxis.Vertical) };

        // Warmup
        _ = ImageStitcher.EstimateFastPath(prev, curr, ScrollAxis.Vertical, Math.Clamp(h / 2, 160, 480), AxisDirection.Trailing);
        _ = ImageStitcher.EvaluateOverlapQuality(prev, curr, ScrollAxis.Vertical, delta, 24);
        _ = LongScrollSeamSelector.RefineAndSelectSeam(strips, curr, h, delta, 20000, false, 0, 0);
        _ = LongScrollSeamSelector.RefineAndSelectSeam(strips, curr, h, delta + 7, 20000, false, 0, 0);

        var tFast = Measure(Iterations, () => ImageStitcher.EstimateFastPath(prev, curr, ScrollAxis.Vertical, Math.Clamp(h / 2, 160, 480), AxisDirection.Trailing));
        var tEval = Measure(Iterations, () => ImageStitcher.EvaluateOverlapQuality(prev, curr, ScrollAxis.Vertical, delta, 24));
        var tSeamFast = Measure(Iterations, () => LongScrollSeamSelector.RefineAndSelectSeam(strips, curr, h, delta, 20000, false, 0, 0));
        var tSeamRef = Measure(Iterations, () => LongScrollSeamSelector.RefineAndSelectSeam(strips, curr, h, delta + 7, 20000, false, 0, 0));

        Console.WriteLine($"  {label}:");
        Console.WriteLine($"    EstimateFastPath      : avg={tFast.avg:F2} ms, p95={tFast.p95:F2} ms");
        Console.WriteLine($"    EvaluateOverlapQuality: avg={tEval.avg:F2} ms, p95={tEval.p95:F2} ms");
        Console.WriteLine($"    RefineSeam (exact)    : avg={tSeamFast.avg:F2} ms, p95={tSeamFast.p95:F2} ms");
        Console.WriteLine($"    RefineSeam (+7px fix) : avg={tSeamRef.avg:F2} ms, p95={tSeamRef.p95:F2} ms");
        Console.WriteLine($"    Total normal frame    : avg={tFast.avg + tSeamFast.avg:F2} ms");
    }

    private static (double avg, double p95) Measure(int iterations, Action action)
    {
        var samples = new double[iterations];
        var sw = new Stopwatch();
        for (int i = 0; i < iterations; i++)
        {
            sw.Restart();
            action();
            sw.Stop();
            samples[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samples);
        return (samples.Average(), samples[(int)(iterations * 0.95)]);
    }
}
