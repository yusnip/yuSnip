using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace ScreenCaptureTool.Core.Capture;

public sealed record QrScanResult(string Text, Rectangle Bounds);

public sealed record QrSegment(string Text, string? Url);

/// <summary>基于 OpenCvSharp QRCodeDetector 的本地二维码扫描服务（支持大小码混合、极小码定位与分块补扫）。</summary>
public static class QrCodeService
{
    private static readonly Regex TokenRegex = new(
        @"\[(?<label>[^\]]+)\]\((?<mdurl>[^\s\)]+)\)|(?<url>(?:https?://|www\.)[^\s\)\]>""'，。！？、；：]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<QrScanResult> DecodeAllWithBounds(Bitmap bitmap)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return Array.Empty<QrScanResult>();

        using var bgr = BitmapToBgrMat(bitmap);
        using var detector = new QRCodeDetector();

        var results = ScanMultiScale(detector, bgr);
        if (results.Count > 0) return results;

        // 反色（深色背景浅色二维码）兜底
        using var inverted = new Mat();
        Cv2.BitwiseNot(bgr, inverted);
        return ScanMultiScale(detector, inverted);
    }

    private static List<QrScanResult> ScanMultiScale(QRCodeDetector detector, Mat source)
    {
        var all = new List<QrScanResult>();

        // 紧贴二维码边缘裁剪的截图缺少 Quiet Zone（静区白边）会导致 OpenCV 漏识，
        // 统一补 28px 白边后再扫，最终坐标扣除偏移即可。
        const int pad = 28;
        using var padded = new Mat();
        Cv2.CopyMakeBorder(source, padded, pad, pad, pad, pad, BorderTypes.Constant, Scalar.White);
        using var work = padded.Clone();

        // 1) 原尺度整图多轮扫（捕获大码、中码）
        DetectIterativeInto(detector, work, scaleDivisor: 1.0, offsetX: -pad, offsetY: -pad, all, source.Width, source.Height);

        // 1b) 4K 超大码降采样补扫（单模块过粗时 OpenCV 原图可能失稳）
        if (Math.Max(work.Width, work.Height) > 1400)
        {
            using var half = new Mat();
            Cv2.Resize(work, half, new OpenCvSharp.Size(work.Width / 2, work.Height / 2), 0, 0, InterpolationFlags.Area);
            int beforeHalf = all.Count;
            DetectIterativeInto(detector, half, scaleDivisor: 0.5, offsetX: -pad, offsetY: -pad, all, source.Width, source.Height);
            if (all.Count > beforeHalf)
            {
                MaskRegions(work, all, beforeHalf, pad);
            }
        }

        // 2) 美化/艺术二维码重建解码（QQ/微信圆形或圆角定位眼、圆点离散模块、彩底彩字渐变、中心 Logo）
        // 提前放在 2× 放大之前：若命中美化码可直接遮盖，大幅减少后续无效扫描耗时
        ScanStylizedQrCodes(detector, work, pad, source.Width, source.Height, all);

        // 3) 遮盖已识别码后，整图 2× 放大再扫（捕获中等小码）
        if (Math.Max(work.Width, work.Height) <= 1600)
        {
            using var upscaled = new Mat();
            Cv2.Resize(work, upscaled, new OpenCvSharp.Size(work.Width * 2, work.Height * 2), 0, 0, InterpolationFlags.Cubic);
            int before = all.Count;
            DetectIterativeInto(detector, upscaled, scaleDivisor: 2.0, offsetX: -pad, offsetY: -pad, all, source.Width, source.Height);
            if (all.Count > before)
            {
                MaskRegions(work, all, before, pad);
            }
        }

        // 4) 定位回字形定位角（1:1:3:1:1 三层嵌套轮廓），裁剪并 4× Cubic + Otsu 锐化解码（专门捕获 35~80px 小码）
        ScanFinderPatternClusters(detector, work, pad, source.Width, source.Height, all);

        // 5) 2×2 重叠分块补扫
        if (work.Width >= 240 && work.Height >= 240)
        {
            ScanOverlappingTiles(detector, work, pad, source.Width, source.Height, all);
        }

        // 6) 兜底增强扫（仅当以上路径完全未识别时才触发：低对比度/屏幕反光 CLAHE、彩码最暗通道、形态学闭合/开运算）
        if (all.Count == 0)
        {
            ScanEnhancedFallback(detector, work, pad, source.Width, source.Height, all);
        }

        return all;
    }

    private static void ScanFinderPatternClusters(QRCodeDetector detector, Mat work, int padOffset, int srcW, int srcH, List<QrScanResult> all)
    {
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(work, gray, ColorConversionCodes.BGR2GRAY);
            using var bin = new Mat();
            Cv2.AdaptiveThreshold(gray, bin, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, 15, 4);
            Cv2.FindContours(bin, out OpenCvSharp.Point[][] contours, out HierarchyIndex[] hierarchy,
                RetrievalModes.Tree, ContourApproximationModes.ApproxSimple);

            var finders = new List<OpenCvSharp.Rect>();
            for (int i = 0; i < contours.Length; i++)
            {
                int c1 = hierarchy[i].Child;
                if (c1 < 0) continue;
                int c2 = hierarchy[c1].Child;
                if (c2 < 0) continue;
                var r = Cv2.BoundingRect(contours[i]);
                if (r.Width < 5 || r.Height < 5 || r.Width > 120 || r.Height > 120) continue;
                double ratio = (double)r.Width / r.Height;
                if (ratio < 0.65 || ratio > 1.55) continue;
                finders.Add(r);
            }

            if (finders.Count == 0) return;

            var used = new bool[finders.Count];
            for (int i = 0; i < finders.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                int minX = finders[i].X, minY = finders[i].Y;
                int maxX = finders[i].Right, maxY = finders[i].Bottom;
                int maxSide = Math.Max(finders[i].Width, finders[i].Height);

                bool changed = true;
                while (changed)
                {
                    changed = false;
                    for (int j = 0; j < finders.Count; j++)
                    {
                        if (used[j]) continue;
                        int s2 = Math.Max(finders[j].Width, finders[j].Height);
                        if (Math.Max(maxSide, s2) > 2.2 * Math.Min(maxSide, s2)) continue;
                        int distLimit = (int)Math.Ceiling(Math.Max(maxSide, s2) * 3.8);
                        if (finders[j].X <= maxX + distLimit && finders[j].Right >= minX - distLimit &&
                            finders[j].Y <= maxY + distLimit && finders[j].Bottom >= minY - distLimit)
                        {
                            used[j] = true;
                            minX = Math.Min(minX, finders[j].X);
                            minY = Math.Min(minY, finders[j].Y);
                            maxX = Math.Max(maxX, finders[j].Right);
                            maxY = Math.Max(maxY, finders[j].Bottom);
                            maxSide = Math.Max(maxSide, s2);
                            changed = true;
                        }
                    }
                }

                int cw = maxX - minX, ch = maxY - minY;
                if (cw < 16 || ch < 16) continue;

                int pad = Math.Max(10, Math.Max(cw, ch) / 3);
                int rx = Math.Max(0, minX - pad);
                int ry = Math.Max(0, minY - pad);
                int rr = Math.Min(work.Width, maxX + pad);
                int rb = Math.Min(work.Height, maxY + pad);
                var roiRect = new OpenCvSharp.Rect(rx, ry, rr - rx, rb - ry);

                using var roi = new Mat(work, roiRect);
                int scale = Math.Min(roi.Width, roi.Height) < 180 ? 4 : 2;
                using var up = new Mat();
                Cv2.Resize(roi, up, new OpenCvSharp.Size(roi.Width * scale, roi.Height * scale), 0, 0, InterpolationFlags.Cubic);

                int beforeCount = all.Count;
                using (var upGray = new Mat())
                using (var otsu = new Mat())
                {
                    Cv2.CvtColor(up, upGray, ColorConversionCodes.BGR2GRAY);
                    Cv2.Threshold(upGray, otsu, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    DetectIterativeInto(detector, otsu, scale, roiRect.X - padOffset, roiRect.Y - padOffset, all, srcW, srcH);
                }

                if (all.Count == beforeCount)
                {
                    DetectIterativeInto(detector, up, scale, roiRect.X - padOffset, roiRect.Y - padOffset, all, srcW, srcH);
                }

                if (all.Count > beforeCount)
                {
                    MaskRegions(work, all, beforeCount, padOffset);
                }
            }
        }
        catch { }
    }

    private static void ScanOverlappingTiles(QRCodeDetector detector, Mat work, int padOffset, int srcW, int srcH, List<QrScanResult> all)
    {
        int halfW = work.Width / 2;
        int halfH = work.Height / 2;
        int overlapX = Math.Max(32, (int)(work.Width * 0.15));
        int overlapY = Math.Max(32, (int)(work.Height * 0.15));

        var tiles = new[]
        {
            new OpenCvSharp.Rect(0, 0, Math.Min(work.Width, halfW + overlapX), Math.Min(work.Height, halfH + overlapY)),
            new OpenCvSharp.Rect(Math.Max(0, halfW - overlapX), 0, work.Width - Math.Max(0, halfW - overlapX), Math.Min(work.Height, halfH + overlapY)),
            new OpenCvSharp.Rect(0, Math.Max(0, halfH - overlapY), Math.Min(work.Width, halfW + overlapX), work.Height - Math.Max(0, halfH - overlapY)),
            new OpenCvSharp.Rect(Math.Max(0, halfW - overlapX), Math.Max(0, halfH - overlapY), work.Width - Math.Max(0, halfW - overlapX), work.Height - Math.Max(0, halfH - overlapY)),
        };

        foreach (var tileRect in tiles)
        {
            if (tileRect.Width < 32 || tileRect.Height < 32) continue;
            using var tile = new Mat(work, tileRect);
            int before = all.Count;

            if (Math.Max(tile.Width, tile.Height) <= 1000)
            {
                using var tileUp = new Mat();
                Cv2.Resize(tile, tileUp, new OpenCvSharp.Size(tile.Width * 2, tile.Height * 2), 0, 0, InterpolationFlags.Cubic);
                DetectIterativeInto(detector, tileUp, scaleDivisor: 2.0, offsetX: tileRect.X - padOffset, offsetY: tileRect.Y - padOffset, all, srcW, srcH);
            }
            else
            {
                DetectIterativeInto(detector, tile, scaleDivisor: 1.0, offsetX: tileRect.X - padOffset, offsetY: tileRect.Y - padOffset, all, srcW, srcH);
            }

            if (all.Count > before)
            {
                MaskRegions(work, all, before, padOffset);
            }
        }
    }

    private static void MaskRegions(Mat work, List<QrScanResult> all, int startIndex, int padOffset = 0)
    {
        for (int i = startIndex; i < all.Count; i++)
        {
            var r = all[i].Bounds;
            int rx = Math.Clamp(r.X + padOffset, 0, Math.Max(0, work.Width - 1));
            int ry = Math.Clamp(r.Y + padOffset, 0, Math.Max(0, work.Height - 1));
            int rw = Math.Clamp(r.Width, 1, work.Width - rx);
            int rh = Math.Clamp(r.Height, 1, work.Height - ry);
            Cv2.Rectangle(work, new OpenCvSharp.Rect(rx, ry, rw, rh), Scalar.White, -1);
        }
    }

    /// <summary>
    /// 将扫码文本拆分为普通文本与可点击链接片段（支持 Markdown `[文字](链接)`、`http(s)://...` 与 `www.xxx` 裸域名）。
    /// </summary>
    public static IReadOnlyList<QrSegment> ParseSegments(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<QrSegment>();

        var segments = new List<QrSegment>();
        int pos = 0;

        foreach (Match m in TokenRegex.Matches(text))
        {
            if (m.Index > pos)
            {
                segments.Add(new QrSegment(text[pos..m.Index], null));
            }

            if (m.Groups["mdurl"].Success)
            {
                string label = m.Groups["label"].Value.Trim();
                string rawUrl = m.Groups["mdurl"].Value.Trim();
                if (rawUrl.Contains('.') || rawUrl.Contains("://", StringComparison.Ordinal))
                {
                    string url = NormalizeUrl(rawUrl);
                    segments.Add(new QrSegment(string.IsNullOrEmpty(label) ? rawUrl : label, url));
                }
                else
                {
                    segments.Add(new QrSegment(m.Value, null));
                }
            }
            else if (m.Groups["url"].Success)
            {
                string rawUrl = m.Groups["url"].Value.TrimEnd('.', ',', ';', '!', '?');
                int trimmedLen = m.Groups["url"].Value.Length - rawUrl.Length;
                segments.Add(new QrSegment(rawUrl, NormalizeUrl(rawUrl)));
                if (trimmedLen > 0)
                {
                    segments.Add(new QrSegment(m.Groups["url"].Value[^trimmedLen..], null));
                }
            }

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
        {
            segments.Add(new QrSegment(text[pos..], null));
        }

        return segments;
    }

    private static string NormalizeUrl(string raw)
    {
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return raw;
        return "https://" + raw;
    }

    private static void DetectIterativeInto(QRCodeDetector detector, Mat work, double scaleDivisor,
        int offsetX, int offsetY, List<QrScanResult> all, int srcW, int srcH)
    {
        int maxW = (int)Math.Max(1, Math.Round(work.Width / scaleDivisor));
        int maxH = (int)Math.Max(1, Math.Round(work.Height / scaleDivisor));

        for (int pass = 0; pass < 4; pass++)
        {
            var found = TryDetectPass(detector, work, scaleDivisor, maxW, maxH);
            if (found.Count == 0) break;

            int added = 0;
            foreach (var item in found)
            {
                int gx = Math.Clamp(item.Bounds.X + offsetX, 0, Math.Max(0, srcW - 1));
                int gy = Math.Clamp(item.Bounds.Y + offsetY, 0, Math.Max(0, srcH - 1));
                int gr = Math.Clamp(item.Bounds.Right + offsetX, gx + 1, srcW);
                int gb = Math.Clamp(item.Bounds.Bottom + offsetY, gy + 1, srcH);
                var globalBounds = new Rectangle(gx, gy, Math.Max(12, gr - gx), Math.Max(12, gb - gy));

                if (!IsDuplicateRegion(all, globalBounds))
                {
                    all.Add(new QrScanResult(item.Text, globalBounds));
                    added++;
                }

                int rx = Math.Clamp((int)Math.Floor(item.Bounds.X * scaleDivisor), 0, Math.Max(0, work.Width - 1));
                int ry = Math.Clamp((int)Math.Floor(item.Bounds.Y * scaleDivisor), 0, Math.Max(0, work.Height - 1));
                int rw = Math.Clamp((int)Math.Ceiling(item.Bounds.Width * scaleDivisor), 1, work.Width - rx);
                int rh = Math.Clamp((int)Math.Ceiling(item.Bounds.Height * scaleDivisor), 1, work.Height - ry);
                Cv2.Rectangle(work, new OpenCvSharp.Rect(rx, ry, rw, rh), Scalar.White, -1);
            }

            if (added == 0) break;
        }
    }

    private static bool IsDuplicateRegion(List<QrScanResult> existing, Rectangle candidate)
    {
        int cx = candidate.X + candidate.Width / 2;
        int cy = candidate.Y + candidate.Height / 2;
        foreach (var item in existing)
        {
            if (item.Bounds.Contains(cx, cy)) return true;
        }
        return false;
    }

    private static List<QrScanResult> TryDetectPass(QRCodeDetector detector, Mat mat, double scaleDivisor, int maxW, int maxH)
    {
        var list = new List<QrScanResult>();

        try
        {
            if (detector.DetectMulti(mat, out Point2f[] points) && points.Length >= 4)
            {
                int quadCount = points.Length / 4;
                string?[]? decoded = null;
                try { detector.DecodeMulti(mat, points, out decoded); } catch { }

                for (int i = 0; i < quadCount; i++)
                {
                    Rectangle rawRect = BoundsFromQuad(points, i * 4, 1.0, mat.Width, mat.Height);
                    Rectangle scaledRect = BoundsFromQuad(points, i * 4, scaleDivisor, maxW, maxH);
                    string? s = decoded != null && i < decoded.Length ? decoded[i] : null;

                    if (string.IsNullOrWhiteSpace(s))
                    {
                        s = TryDecodeCroppedQuad(detector, mat, rawRect);
                    }

                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        list.Add(new QrScanResult(s, scaledRect));
                    }
                }
            }
        }
        catch { }

        if (list.Count > 0) return list;

        try
        {
            string? single = detector.DetectAndDecode(mat, out Point2f[] pts);
            if (!string.IsNullOrWhiteSpace(single))
            {
                Rectangle bounds = pts is { Length: >= 4 }
                    ? BoundsFromQuad(pts, 0, scaleDivisor, maxW, maxH)
                    : new Rectangle(0, 0, maxW, maxH);
                list.Add(new QrScanResult(single, bounds));
            }
        }
        catch { }

        return list;
    }

    private static string? TryDecodeCroppedQuad(QRCodeDetector detector, Mat mat, Rectangle rawRect)
    {
        try
        {
            int pad = Math.Max(12, Math.Max(rawRect.Width, rawRect.Height) / 5);
            int x = Math.Max(0, rawRect.X - pad);
            int y = Math.Max(0, rawRect.Y - pad);
            int r = Math.Min(mat.Width, rawRect.Right + pad);
            int b = Math.Min(mat.Height, rawRect.Bottom + pad);
            if (r - x <= 8 || b - y <= 8) return null;

            using var roi = new Mat(mat, new OpenCvSharp.Rect(x, y, r - x, b - y));
            string? s = detector.DetectAndDecode(roi, out _);
            if (!string.IsNullOrWhiteSpace(s)) return s;

            if (Math.Min(roi.Width, roi.Height) < 240)
            {
                using var up = new Mat();
                Cv2.Resize(roi, up, new OpenCvSharp.Size(roi.Width * 2, roi.Height * 2), 0, 0, InterpolationFlags.Cubic);
                s = detector.DetectAndDecode(up, out _);
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        catch { }
        return null;
    }

    private static Rectangle BoundsFromQuad(Point2f[] points, int offset, double scaleDivisor, int maxW, int maxH)
    {
        if (offset + 3 >= points.Length) return new Rectangle(0, 0, maxW, maxH);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int j = 0; j < 4; j++)
        {
            Point2f p = points[offset + j];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        int x = Math.Clamp((int)Math.Floor(minX / scaleDivisor), 0, Math.Max(0, maxW - 1));
        int y = Math.Clamp((int)Math.Floor(minY / scaleDivisor), 0, Math.Max(0, maxH - 1));
        int r = Math.Clamp((int)Math.Ceiling(maxX / scaleDivisor), x + 1, maxW);
        int b = Math.Clamp((int)Math.Ceiling(maxY / scaleDivisor), y + 1, maxH);
        return new Rectangle(x, y, Math.Max(16, r - x), Math.Max(16, b - y));
    }

    private readonly record struct StylizedFinder(OpenCvSharp.Rect Box, Point2f Center, double Size);

    /// <summary>
    /// 针对美化二维码（如 QQ 群/个人名片二维码：圆形同心定位眼 + 离散圆点模块 + 浅青/淡紫渐变 + 中心 Logo）的重建解码通道：
    /// 1) 提取 RGB 最暗通道 min(B,G,R)，拉满浅彩前景与白底对比度；
    /// 2) 寻找三层同心嵌套定位眼中心（兼容方眼与圆眼），按正交等腰直角三角形配对 TL/TR/BL；
    /// 3) 在二维码 ROI 内做局部自适应/高分位阈值，避免外部黑字拉低阈值吞掉浅色渐变点；
    /// 4) 用定时图案（第 6 行/列 1-0-1-0 交替）锁定精确版本 N 与仿射网格向量 (vx, vy)；
    /// 5) 逐格采样重建标准黑白方块 QR 合成图并补齐标准 7×7 定位眼，交给 QRCodeDetector 毫秒级解码。
    /// </summary>
    private static void ScanStylizedQrCodes(QRCodeDetector detector, Mat work, int padOffset, int srcW, int srcH, List<QrScanResult> all)
    {
        try
        {
            if (work.Width < 40 || work.Height < 40) return;

            using var minCh = ComputeMinChannel(work);
            var finders = FindConcentricFinders(work, minCh);
            if (finders.Count < 3) return;

            // 防止异常噪声图产生过多组合：按尺寸从大到小最多取前 24 个候选定位眼
            if (finders.Count > 24)
            {
                finders.Sort((a, b) => b.Size.CompareTo(a.Size));
                finders.RemoveRange(24, finders.Count - 24);
            }

            var usedFinder = new bool[finders.Count];
            int n = finders.Count;
            for (int i = 0; i < n; i++)
            {
                if (usedFinder[i]) continue;
                for (int j = i + 1; j < n; j++)
                {
                    if (usedFinder[j]) continue;
                    if (!AreFinderSizesCompatible(finders[i].Size, finders[j].Size)) continue;

                    for (int k = j + 1; k < n; k++)
                    {
                        if (usedFinder[i] || usedFinder[j] || usedFinder[k]) continue;
                        if (!AreFinderSizesCompatible(finders[i].Size, finders[k].Size)) continue;
                        if (!AreFinderSizesCompatible(finders[j].Size, finders[k].Size)) continue;

                        if (!TryOrderTriplet(finders[i], finders[j], finders[k],
                                out var tl, out var tr, out var bl))
                            continue;

                        int before = all.Count;
                        if (TryDecodeStylizedTriplet(detector, work, minCh, tl, tr, bl, padOffset, srcW, srcH, all))
                        {
                            usedFinder[i] = usedFinder[j] = usedFinder[k] = true;
                            if (all.Count > before)
                            {
                                MaskRegions(work, all, before, padOffset);
                            }
                            break;
                        }
                    }
                }
            }
        }
        catch { }
    }

    private static Mat ComputeMinChannel(Mat bgr)
    {
        if (bgr.Channels() == 1) return bgr.Clone();
        Mat[] ch = Cv2.Split(bgr);
        try
        {
            using var min01 = new Mat();
            var minAll = new Mat();
            Cv2.Min(ch[0], ch[1], min01);
            Cv2.Min(min01, ch[2], minAll);
            return minAll;
        }
        finally
        {
            foreach (var c in ch) c.Dispose();
        }
    }

    private static List<StylizedFinder> FindConcentricFinders(Mat bgr, Mat minCh)
    {
        var result = new List<StylizedFinder>();

        void CollectFromBinary(Mat binInv)
        {
            Cv2.FindContours(binInv, out OpenCvSharp.Point[][] contours, out HierarchyIndex[] hier,
                RetrievalModes.Tree, ContourApproximationModes.ApproxSimple);

            for (int i = 0; i < contours.Length; i++)
            {
                int c1 = hier[i].Child;
                if (c1 < 0) continue;
                int c2 = hier[c1].Child;
                if (c2 < 0) continue;

                var r0 = Cv2.BoundingRect(contours[i]);
                if (r0.Width < 10 || r0.Height < 10) continue;
                double aspect = (double)r0.Width / r0.Height;
                if (aspect < 0.76 || aspect > 1.32) continue;

                var r2 = Cv2.BoundingRect(contours[c2]);
                double coreRatio = (double)r2.Width / r0.Width;
                if (coreRatio < 0.18 || coreRatio > 0.65) continue;

                var c0 = new Point2f(r0.X + r0.Width * 0.5f, r0.Y + r0.Height * 0.5f);
                var cc2 = new Point2f(r2.X + r2.Width * 0.5f, r2.Y + r2.Height * 0.5f);
                double centerShift = Math.Sqrt((c0.X - cc2.X) * (c0.X - cc2.X) + (c0.Y - cc2.Y) * (c0.Y - cc2.Y));
                if (centerShift > r0.Width * 0.18) continue;

                double size = (r0.Width + r0.Height) * 0.5;
                bool dup = false;
                for (int existing = 0; existing < result.Count; existing++)
                {
                    double dx = result[existing].Center.X - c0.X;
                    double dy = result[existing].Center.Y - c0.Y;
                    if (Math.Sqrt(dx * dx + dy * dy) < Math.Max(size, result[existing].Size) * 0.35)
                    {
                        dup = true;
                        break;
                    }
                }
                if (!dup) result.Add(new StylizedFinder(r0, c0, size));
            }
        }

        // 1) Otsu 二值化（适合干净卡片上的彩色/黑白定位眼）
        using (var binOtsu = new Mat())
        {
            Cv2.Threshold(minCh, binOtsu, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
            CollectFromBinary(binOtsu);
        }

        // 2) 自适应阈值补检（防止画面其他区域深色干扰拉低 Otsu 阈值导致浅色定位眼漏检）
        if (result.Count < 3)
        {
            using var binAdapt = new Mat();
            Cv2.AdaptiveThreshold(minCh, binAdapt, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, 31, 6);
            CollectFromBinary(binAdapt);
        }

        // 3) 彩底彩字海报兜底（例如黄底红码、蓝底紫码等 min(B,G,R) 对比度不足时，分通道找同心定位眼）
        if (result.Count < 3 && bgr.Channels() >= 3)
        {
            Mat[] channels = Cv2.Split(bgr);
            try
            {
                for (int ci = 0; ci < 3 && result.Count < 3; ci++)
                {
                    using var chBin = new Mat();
                    Cv2.AdaptiveThreshold(channels[ci], chBin, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, 31, 6);
                    CollectFromBinary(chBin);
                }
            }
            finally
            {
                foreach (var ch in channels) ch.Dispose();
            }
        }

        return result;
    }

    private static bool AreFinderSizesCompatible(double a, double b)
    {
        double lo = Math.Min(a, b);
        double hi = Math.Max(a, b);
        return lo > 0 && hi / lo <= 1.45;
    }

    private static bool TryOrderTriplet(
        StylizedFinder f0, StylizedFinder f1, StylizedFinder f2,
        out StylizedFinder tl, out StylizedFinder tr, out StylizedFinder bl)
    {
        tl = tr = bl = default;
        double d01 = Dist(f0.Center, f1.Center);
        double d12 = Dist(f1.Center, f2.Center);
        double d20 = Dist(f2.Center, f0.Center);

        StylizedFinder corner, a, b;
        if (d12 >= d01 && d12 >= d20) { corner = f0; a = f1; b = f2; }
        else if (d20 >= d01 && d20 >= d12) { corner = f1; a = f0; b = f2; }
        else { corner = f2; a = f0; b = f1; }

        double lenA = Dist(corner.Center, a.Center);
        double lenB = Dist(corner.Center, b.Center);
        double avgFinder = (f0.Size + f1.Size + f2.Size) / 3.0;
        if (lenA < avgFinder * 1.4 || lenB < avgFinder * 1.4) return false;
        if (Math.Max(lenA, lenB) > avgFinder * 12.5) return false;
        if (Math.Abs(lenA - lenB) / Math.Max(lenA, lenB) > 0.16) return false;

        double ax = a.Center.X - corner.Center.X, ay = a.Center.Y - corner.Center.Y;
        double bx = b.Center.X - corner.Center.X, by = b.Center.Y - corner.Center.Y;
        double cosAngle = (ax * bx + ay * by) / (lenA * lenB);
        if (Math.Abs(cosAngle) > 0.18) return false; // 要求接近 90°（允许 ±10° 透视倾斜）

        // 屏幕坐标系（Y 向下）中，从 TL→TR 到 TL→BL 顺时针旋转的叉积 > 0
        double cross = ax * by - ay * bx;
        tl = corner;
        if (cross > 0) { tr = a; bl = b; }
        else { tr = b; bl = a; }
        return true;
    }

    private static double Dist(Point2f a, Point2f b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static bool TryDecodeStylizedTriplet(
        QRCodeDetector detector,
        Mat bgr,
        Mat minCh,
        StylizedFinder tl, StylizedFinder tr, StylizedFinder bl,
        int padOffset, int srcW, int srcH,
        List<QrScanResult> all)
    {
        double avgFinder = (tl.Size + tr.Size + bl.Size) / 3.0;
        double spanX = Dist(tl.Center, tr.Center);
        double spanY = Dist(tl.Center, bl.Center);
        double estModules = ((spanX + spanY) * 0.5) / (avgFinder / 7.0) + 7.0;

        // 裁剪二维码局部 ROI 计算局部阈值（排除外部黑字/深色背景对阈值的污染）
        double estVxX = (tr.Center.X - tl.Center.X) / Math.Max(14.0, estModules - 7.0);
        double estVxY = (tr.Center.Y - tl.Center.Y) / Math.Max(14.0, estModules - 7.0);
        double estVyX = (bl.Center.X - tl.Center.X) / Math.Max(14.0, estModules - 7.0);
        double estVyY = (bl.Center.Y - tl.Center.Y) / Math.Max(14.0, estModules - 7.0);

        Point2f[] estCorners =
        {
            new((float)(tl.Center.X - 4.0 * estVxX - 4.0 * estVyX), (float)(tl.Center.Y - 4.0 * estVxY - 4.0 * estVyY)),
            new((float)(tr.Center.X + 4.0 * estVxX - 4.0 * estVyX), (float)(tr.Center.Y + 4.0 * estVxY - 4.0 * estVyY)),
            new((float)(bl.Center.X - 4.0 * estVxX + 4.0 * estVyX), (float)(bl.Center.Y - 4.0 * estVxY + 4.0 * estVyY)),
            new((float)(tr.Center.X + bl.Center.X - tl.Center.X + 4.0 * estVxX + 4.0 * estVyX),
                (float)(tr.Center.Y + bl.Center.Y - tl.Center.Y + 4.0 * estVxY + 4.0 * estVyY)),
        };

        int roiX0 = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(estCorners[0].X, estCorners[1].X), Math.Min(estCorners[2].X, estCorners[3].X))), 0, minCh.Width - 1);
        int roiY0 = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(estCorners[0].Y, estCorners[1].Y), Math.Min(estCorners[2].Y, estCorners[3].Y))), 0, minCh.Height - 1);
        int roiX1 = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(estCorners[0].X, estCorners[1].X), Math.Max(estCorners[2].X, estCorners[3].X))), roiX0 + 1, minCh.Width);
        int roiY1 = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(estCorners[0].Y, estCorners[1].Y), Math.Max(estCorners[2].Y, estCorners[3].Y))), roiY0 + 1, minCh.Height);
        var roiRect = new OpenCvSharp.Rect(roiX0, roiY0, roiX1 - roiX0, roiY1 - roiY0);
        if (roiRect.Width < 30 || roiRect.Height < 30) return false;

        using var roiMin = new Mat(minCh, roiRect);
        using var roiBgr = new Mat(bgr, roiRect);

        // 构造候选前景掩码：
        // 1) ROI 局部 Otsu（排除外部黑字后，自然适应单色/浅彩渐变）；
        // 2) 基于 ROI 亮底高分位（92%）下浮阈值（专门应对跨角剧烈浅彩渐变，例如青色→淡紫）；
        // 3) 基于静区背景色 BGR 的色差掩码（适配黄底红码、蓝底白码、绿底深绿码等任意彩底彩字）；
        // 4) 局部自适应阈值（应对阴影/光照不均）。
        double bgHigh = EstimatePercentile(roiMin, 0.92);
        var masks = new List<Mat>(4);
        try
        {
            var mOtsu = new Mat();
            Cv2.Threshold(roiMin, mOtsu, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
            masks.Add(mOtsu);

            if (bgHigh >= 180)
            {
                var mBg = new Mat();
                double thr = Math.Max(60, bgHigh - 32);
                Cv2.Threshold(roiMin, mBg, thr, 255, ThresholdTypes.BinaryInv);
                masks.Add(mBg);
            }

            if (roiBgr.Channels() >= 3)
            {
                var mColorDist = BuildColorDistanceMask(roiBgr);
                if (mColorDist != null) masks.Add(mColorDist);
            }

            int blockSize = Math.Max(15, ((int)Math.Round(avgFinder * 0.85)) | 1);
            var mAdapt = new Mat();
            Cv2.AdaptiveThreshold(roiMin, mAdapt, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, blockSize, 8);
            masks.Add(mAdapt);

            // 按定时图案得分排序候选 QR 维度 N（21..77，支持至 Version 15 高密度长内容二维码）
            var candidates = new List<(int N, double Score)>();
            for (int N = 21; N <= 77; N += 4)
            {
                if (Math.Abs(N - estModules) > 10.5) continue;
                double bestScore = 0;
                foreach (var mask in masks)
                {
                    double s = ScoreTimingPattern(mask, roiRect.X, roiRect.Y, tl.Center, tr.Center, bl.Center, N);
                    if (s > bestScore) bestScore = s;
                }
                if (bestScore >= 0.70) candidates.Add((N, bestScore));
            }

            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            int tryLimit = Math.Min(2, candidates.Count);

            for (int ci = 0; ci < tryLimit; ci++)
            {
                int N = candidates[ci].N;
                double vxX = (tr.Center.X - tl.Center.X) / (N - 7.0);
                double vxY = (tr.Center.Y - tl.Center.Y) / (N - 7.0);
                double vyX = (bl.Center.X - tl.Center.X) / (N - 7.0);
                double vyY = (bl.Center.Y - tl.Center.Y) / (N - 7.0);

                foreach (var mask in masks)
                {
                    string? decoded = ReconstructAndDecode(detector, mask, roiRect.X, roiRect.Y,
                        tl.Center, vxX, vxY, vyX, vyY, N, allowJitter: ci == 0);
                    if (!string.IsNullOrWhiteSpace(decoded))
                    {
                        var paddedBounds = ComputeStylizedBounds(tl.Center, vxX, vxY, vyX, vyY, N, minCh.Width, minCh.Height);
                        int gx = Math.Clamp(paddedBounds.X - padOffset, 0, Math.Max(0, srcW - 1));
                        int gy = Math.Clamp(paddedBounds.Y - padOffset, 0, Math.Max(0, srcH - 1));
                        int gr = Math.Clamp(paddedBounds.Right - padOffset, gx + 1, srcW);
                        int gb = Math.Clamp(paddedBounds.Bottom - padOffset, gy + 1, srcH);
                        var bounds = new Rectangle(gx, gy, Math.Max(16, gr - gx), Math.Max(16, gb - gy));

                        if (!IsDuplicateRegion(all, bounds))
                        {
                            all.Add(new QrScanResult(decoded!, bounds));
                        }
                        return true;
                    }
                }
            }
        }
        finally
        {
            foreach (var m in masks) m.Dispose();
        }

        return false;
    }

    private static Mat? BuildColorDistanceMask(Mat roiBgr)
    {
        try
        {
            // 采样 ROI 外圈 2px 静区边框的中位背景色 BGR
            var bs = new List<byte>();
            var gs = new List<byte>();
            var rs = new List<byte>();
            int w = roiBgr.Width, h = roiBgr.Height;
            int stepX = Math.Max(1, w / 32);
            int stepY = Math.Max(1, h / 32);
            for (int x = 0; x < w; x += stepX)
            {
                var pTop = roiBgr.At<Vec3b>(0, x);
                var pBot = roiBgr.At<Vec3b>(h - 1, x);
                bs.Add(pTop.Item0); gs.Add(pTop.Item1); rs.Add(pTop.Item2);
                bs.Add(pBot.Item0); gs.Add(pBot.Item1); rs.Add(pBot.Item2);
            }
            for (int y = 0; y < h; y += stepY)
            {
                var pLeft = roiBgr.At<Vec3b>(y, 0);
                var pRight = roiBgr.At<Vec3b>(y, w - 1);
                bs.Add(pLeft.Item0); gs.Add(pLeft.Item1); rs.Add(pLeft.Item2);
                bs.Add(pRight.Item0); gs.Add(pRight.Item1); rs.Add(pRight.Item2);
            }
            if (bs.Count == 0) return null;
            bs.Sort(); gs.Sort(); rs.Sort();
            var bg = new Scalar(bs[bs.Count / 2], gs[gs.Count / 2], rs[rs.Count / 2]);

            using var diff = new Mat();
            Cv2.Absdiff(roiBgr, bg, diff);
            Mat[] dch = Cv2.Split(diff);
            using var max01 = new Mat();
            using var maxDist = new Mat();
            try
            {
                Cv2.Max(dch[0], dch[1], max01);
                Cv2.Max(max01, dch[2], maxDist);
            }
            finally
            {
                foreach (var c in dch) c.Dispose();
            }

            var mask = new Mat();
            Cv2.Threshold(maxDist, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            return mask;
        }
        catch
        {
            return null;
        }
    }

    private static double EstimatePercentile(Mat gray8, double p)
    {
        var hist = new int[256];
        int stepY = Math.Max(1, gray8.Height / 64);
        int stepX = Math.Max(1, gray8.Width / 64);
        int total = 0;
        for (int y = 0; y < gray8.Height; y += stepY)
        {
            for (int x = 0; x < gray8.Width; x += stepX)
            {
                hist[gray8.At<byte>(y, x)]++;
                total++;
            }
        }
        int target = (int)(total * p);
        int acc = 0;
        for (int v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (acc >= target) return v;
        }
        return 255;
    }

    private static double ScoreTimingPattern(Mat mask, int offX, int offY, Point2f tl, Point2f tr, Point2f bl, int N)
    {
        double vxX = (tr.X - tl.X) / (N - 7.0);
        double vxY = (tr.Y - tl.Y) / (N - 7.0);
        double vyX = (bl.X - tl.X) / (N - 7.0);
        double vyY = (bl.Y - tl.Y) / (N - 7.0);

        int hits = 0, total = 0;
        for (int m = 8; m <= N - 9; m++)
        {
            bool expectBlack = (m % 2 == 0);
            // 横向第 6 行
            int hx = (int)Math.Round(tl.X + (m - 3.0) * vxX + 3.0 * vyX) - offX;
            int hy = (int)Math.Round(tl.Y + (m - 3.0) * vxY + 3.0 * vyY) - offY;
            if (hx >= 0 && hx < mask.Width && hy >= 0 && hy < mask.Height)
            {
                if ((mask.At<byte>(hy, hx) > 127) == expectBlack) hits++;
                total++;
            }
            // 纵向第 6 列
            int vx = (int)Math.Round(tl.X + 3.0 * vxX + (m - 3.0) * vyX) - offX;
            int vy = (int)Math.Round(tl.Y + 3.0 * vxY + (m - 3.0) * vyY) - offY;
            if (vx >= 0 && vx < mask.Width && vy >= 0 && vy < mask.Height)
            {
                if ((mask.At<byte>(vy, vx) > 127) == expectBlack) hits++;
                total++;
            }
        }
        return total == 0 ? 0 : (double)hits / total;
    }

    private static string? ReconstructAndDecode(
        QRCodeDetector detector, Mat mask, int offX, int offY,
        Point2f tl, double vxX, double vxY, double vyX, double vyY, int N, bool allowJitter)
    {
        const int cell = 8;
        const int quiet = 4;
        int imgSize = (N + quiet * 2) * cell;
        double modPx = Math.Min(Math.Sqrt(vxX * vxX + vxY * vxY), Math.Sqrt(vyX * vyX + vyY * vyY));
        int half = Math.Clamp((int)Math.Round(modPx * 0.24), 1, 6);

        (double dx, double dy)[] shifts = allowJitter
            ? new[] { (0.0, 0.0), (0.14, 0.0), (-0.14, 0.0), (0.0, 0.14), (0.0, -0.14) }
            : new[] { (0.0, 0.0) };

        double[] fillThresholds = { 0.28, 0.42, 0.56 };

        foreach (var (jx, jy) in shifts)
        {
            var fills = new double[N, N];
            for (int r = 0; r < N; r++)
            {
                for (int c = 0; c < N; c++)
                {
                    double cx = tl.X + (c - 3.0 + jx) * vxX + (r - 3.0 + jy) * vyX - offX;
                    double cy = tl.Y + (c - 3.0 + jx) * vxY + (r - 3.0 + jy) * vyY - offY;
                    int x0 = Math.Clamp((int)Math.Round(cx) - half, 0, mask.Width - 1);
                    int y0 = Math.Clamp((int)Math.Round(cy) - half, 0, mask.Height - 1);
                    int x1 = Math.Clamp((int)Math.Round(cx) + half + 1, x0 + 1, mask.Width);
                    int y1 = Math.Clamp((int)Math.Round(cy) + half + 1, y0 + 1, mask.Height);
                    using var patch = new Mat(mask, new OpenCvSharp.Rect(x0, y0, x1 - x0, y1 - y0));
                    fills[r, c] = Cv2.Mean(patch).Val0 / 255.0;
                }
            }

            foreach (double fillThreshold in fillThresholds)
            {
                using var synth = new Mat(imgSize, imgSize, MatType.CV_8UC1, Scalar.White);
                for (int r = 0; r < N; r++)
                {
                    for (int c = 0; c < N; c++)
                    {
                        if (fills[r, c] >= fillThreshold)
                        {
                            Cv2.Rectangle(synth, new OpenCvSharp.Rect((c + quiet) * cell, (r + quiet) * cell, cell, cell), Scalar.Black, -1);
                        }
                    }
                }

                // 覆盖三个标准 7×7 方形定位眼，让圆形/艺术定位眼还原为标准二维码定位角
                StampCanonicalFinder(synth, 3, 3, quiet, cell);
                StampCanonicalFinder(synth, 3, N - 4, quiet, cell);
                StampCanonicalFinder(synth, N - 4, 3, quiet, cell);

                string txt = detector.DetectAndDecode(synth, out _);
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
            }
        }

        return null;
    }

    /// <summary>
    /// 仅在前序通道全部未命中时执行的增强兜底：
    /// 覆盖低对比度/强反光（CLAHE）、浅彩前景（min(B,G,R)+Otsu）、离散点融合（Erode）、糊边/粗点分离（Dilate）与红/绿/蓝单通道彩底彩字码。
    /// </summary>
    private static void ScanEnhancedFallback(QRCodeDetector detector, Mat work, int padOffset, int srcW, int srcH, List<QrScanResult> all)
    {
        try
        {
            using var gray = new Mat();
            if (work.Channels() >= 3) Cv2.CvtColor(work, gray, ColorConversionCodes.BGR2GRAY);
            else work.CopyTo(gray);

            // 1) CLAHE 局部对比度增强（救回低对比度/屏幕反光/灰底码）
            using (var clahe = Cv2.CreateCLAHE(3.0, new OpenCvSharp.Size(8, 8)))
            using (var enhanced = new Mat())
            {
                clahe.Apply(gray, enhanced);
                DetectIterativeInto(detector, enhanced, 1.0, -padOffset, -padOffset, all, srcW, srcH);
                if (all.Count > 0) return;
            }

            // 2) 最暗通道 + Otsu + 形态学 Erode(点阵融合) / Dilate(粘连分离)
            using (var minCh = ComputeMinChannel(work))
            using (var otsu = new Mat())
            {
                Cv2.Threshold(minCh, otsu, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                DetectIterativeInto(detector, otsu, 1.0, -padOffset, -padOffset, all, srcW, srcH);
                if (all.Count > 0) return;

                using var k3 = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(3, 3));
                using (var eroded = new Mat())
                {
                    Cv2.Erode(otsu, eroded, k3);
                    DetectIterativeInto(detector, eroded, 1.0, -padOffset, -padOffset, all, srcW, srcH);
                    if (all.Count > 0) return;
                }
                using (var dilated = new Mat())
                {
                    Cv2.Dilate(otsu, dilated, k3);
                    DetectIterativeInto(detector, dilated, 1.0, -padOffset, -padOffset, all, srcW, srcH);
                    if (all.Count > 0) return;
                }
            }

            // 3) 分离 R/G/B 单通道（救回黄底红码、蓝底绿码等灰度等亮度彩码）
            if (work.Channels() >= 3)
            {
                Mat[] channels = Cv2.Split(work);
                try
                {
                    for (int i = 0; i < 3; i++)
                    {
                        DetectIterativeInto(detector, channels[i], 1.0, -padOffset, -padOffset, all, srcW, srcH);
                        if (all.Count > 0) return;
                    }
                }
                finally
                {
                    foreach (var c in channels) c.Dispose();
                }
            }
        }
        catch { }
    }

    private static void StampCanonicalFinder(Mat synth, int cr, int cc, int quiet, int cell)
    {
        for (int dr = -3; dr <= 3; dr++)
        {
            for (int dc = -3; dc <= 3; dc++)
            {
                int cheb = Math.Max(Math.Abs(dr), Math.Abs(dc));
                bool isBlack = cheb == 3 || cheb <= 1;
                Cv2.Rectangle(synth,
                    new OpenCvSharp.Rect((cc + dc + quiet) * cell, (cr + dr + quiet) * cell, cell, cell),
                    isBlack ? Scalar.Black : Scalar.White, -1);
            }
        }
    }

    private static Rectangle ComputeStylizedBounds(Point2f tl, double vxX, double vxY, double vyX, double vyY, int N, int maxW, int maxH)
    {
        Point2f[] corners =
        {
            new((float)(tl.X - 3.5 * vxX - 3.5 * vyX), (float)(tl.Y - 3.5 * vxY - 3.5 * vyY)),
            new((float)(tl.X + (N - 3.5) * vxX - 3.5 * vyX), (float)(tl.Y + (N - 3.5) * vxY - 3.5 * vyY)),
            new((float)(tl.X + (N - 3.5) * vxX + (N - 3.5) * vyX), (float)(tl.Y + (N - 3.5) * vxY + (N - 3.5) * vyY)),
            new((float)(tl.X - 3.5 * vxX + (N - 3.5) * vyX), (float)(tl.Y - 3.5 * vxY + (N - 3.5) * vyY)),
        };
        return BoundsFromQuad(corners, 0, 1.0, maxW, maxH);
    }

    private static Mat BitmapToBgrMat(Bitmap bitmap)
    {
        int w = bitmap.Width;
        int h = bitmap.Height;
        var rect = new Rectangle(0, 0, w, h);
        var bmpData = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            using var bgraMat = Mat.FromPixelData(h, w, MatType.CV_8UC4, bmpData.Scan0, bmpData.Stride);
            var bgrMat = new Mat();
            Cv2.CvtColor(bgraMat, bgrMat, ColorConversionCodes.BGRA2BGR);
            return bgrMat;
        }
        finally
        {
            bitmap.UnlockBits(bmpData);
        }
    }
}
