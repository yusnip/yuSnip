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
        using var work = source.Clone();

        // 1) 原尺度整图多轮扫（捕获大码、中码）
        DetectIterativeInto(detector, work, scaleDivisor: 1.0, offsetX: 0, offsetY: 0, all);

        // 2) 遮盖已识别大码后，整图 2× 放大再扫（捕获中等小码）
        if (Math.Max(work.Width, work.Height) <= 1600)
        {
            using var upscaled = new Mat();
            Cv2.Resize(work, upscaled, new OpenCvSharp.Size(work.Width * 2, work.Height * 2), 0, 0, InterpolationFlags.Cubic);
            int before = all.Count;
            DetectIterativeInto(detector, upscaled, scaleDivisor: 2.0, offsetX: 0, offsetY: 0, all);
            if (all.Count > before)
            {
                MaskRegions(work, all, before);
            }
        }

        // 3) 定位回字形定位角（1:1:3:1:1 三层嵌套轮廓），裁剪并 4× Cubic + Otsu 锐化解码（专门捕获 35~80px 小码）
        ScanFinderPatternClusters(detector, work, all);

        // 4) 2×2 重叠分块补扫
        if (work.Width >= 240 && work.Height >= 240)
        {
            ScanOverlappingTiles(detector, work, all);
        }

        return all;
    }

    private static void ScanFinderPatternClusters(QRCodeDetector detector, Mat work, List<QrScanResult> all)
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
                    DetectIterativeInto(detector, otsu, scale, roiRect.X, roiRect.Y, all);
                }

                if (all.Count == beforeCount)
                {
                    DetectIterativeInto(detector, up, scale, roiRect.X, roiRect.Y, all);
                }

                if (all.Count > beforeCount)
                {
                    MaskRegions(work, all, beforeCount);
                }
            }
        }
        catch { }
    }

    private static void ScanOverlappingTiles(QRCodeDetector detector, Mat work, List<QrScanResult> all)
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
                DetectIterativeInto(detector, tileUp, scaleDivisor: 2.0, offsetX: tileRect.X, offsetY: tileRect.Y, all);
            }
            else
            {
                DetectIterativeInto(detector, tile, scaleDivisor: 1.0, offsetX: tileRect.X, offsetY: tileRect.Y, all);
            }

            if (all.Count > before)
            {
                MaskRegions(work, all, before);
            }
        }
    }

    private static void MaskRegions(Mat work, List<QrScanResult> all, int startIndex)
    {
        for (int i = startIndex; i < all.Count; i++)
        {
            var r = all[i].Bounds;
            int rx = Math.Clamp(r.X, 0, Math.Max(0, work.Width - 1));
            int ry = Math.Clamp(r.Y, 0, Math.Max(0, work.Height - 1));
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
        int offsetX, int offsetY, List<QrScanResult> all)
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
                var globalBounds = new Rectangle(
                    item.Bounds.X + offsetX,
                    item.Bounds.Y + offsetY,
                    item.Bounds.Width,
                    item.Bounds.Height);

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
