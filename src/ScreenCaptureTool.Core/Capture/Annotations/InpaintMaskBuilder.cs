#nullable enable

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>局部背景修复的 ROI 掩膜构建结果。</summary>
public sealed record InpaintRoiMaskResult(
    Rectangle RoiInSource,
    Rectangle MaskRectInRoi,
    byte[] RoiMask,
    bool ClosedLoopFilled);

/// <summary>
/// 「消除」工具的掩膜构建器与智能闭合圈选检测器：
/// 画笔涂抹首尾接近闭合或路径自交成环时，自动将闭环内部一并纳入消除区域；否则仅消除涂抹笔迹本身。
/// </summary>
public static class InpaintMaskBuilder
{
    private const int MaxLoopDetectPoints = 120;

    /// <summary>
    /// 检测自由画笔轨迹是否构成闭合圈选（支持首尾接近闭合与路径自交成环）。
    /// 返回的 <paramref name="polygon"/> 为源坐标系下的闭合多边形顶点。
    /// </summary>
    public static bool TryDetectClosedLoopPolygon(IReadOnlyList<PointF> points, float diameter, out PointF[]? polygon)
    {
        polygon = null;
        if (points == null || points.Count < 8) return false;

        float totalLen = 0f;
        float minX = points[0].X, maxX = points[0].X;
        float minY = points[0].Y, maxY = points[0].Y;
        for (int i = 1; i < points.Count; i++)
        {
            float dx = points[i].X - points[i - 1].X;
            float dy = points[i].Y - points[i - 1].Y;
            totalLen += MathF.Sqrt(dx * dx + dy * dy);
            if (points[i].X < minX) minX = points[i].X;
            if (points[i].X > maxX) maxX = points[i].X;
            if (points[i].Y < minY) minY = points[i].Y;
            if (points[i].Y > maxY) maxY = points[i].Y;
        }

        if (totalLen < Math.Max(diameter * 2.5f, 48f)) return false;

        float bw = maxX - minX;
        float bh = maxY - minY;
        if (bw < 6f || bh < 6f) return false;

        float areaThresh = Math.Max(diameter * diameter * 0.5f, bw * bh * 0.12f);

        // 抽稀到 ≤ MaxLoopDetectPoints 个点，确保拖拽实时检测 O(N²) < 0.1ms
        List<PointF> poly = Decimate(points, MaxLoopDetectPoints);

        // 判据 1：首尾接近闭合
        float closeDist = Math.Clamp(Math.Max(diameter * 2.2f, Math.Min(bw, bh) * 0.28f), 28f, 140f);
        float endDx = poly[0].X - poly[^1].X;
        float endDy = poly[0].Y - poly[^1].Y;
        if (endDx * endDx + endDy * endDy <= closeDist * closeDist)
        {
            float absArea = MathF.Abs(SignedArea(poly));
            if (absArea >= areaThresh)
            {
                polygon = poly.ToArray();
                return true;
            }
        }

        // 判据 2：路径自交成环（取面积最大的有效子闭环）
        float bestArea = 0f;
        PointF[]? bestLoop = null;
        int segCount = poly.Count - 1;
        for (int i = 0; i < segCount; i++)
        {
            PointF a1 = poly[i];
            PointF a2 = poly[i + 1];
            for (int j = i + 4; j < segCount; j++)
            {
                PointF b1 = poly[j];
                PointF b2 = poly[j + 1];
                if (!TrySegmentIntersect(a1, a2, b1, b2, out PointF hit)) continue;

                int loopLen = (j - i) + 2;
                var candidate = new List<PointF>(loopLen) { hit };
                for (int k = i + 1; k <= j; k++) candidate.Add(poly[k]);

                float absArea = MathF.Abs(SignedArea(candidate));
                if (absArea >= areaThresh && absArea > bestArea)
                {
                    bestArea = absArea;
                    bestLoop = candidate.ToArray();
                }
            }
        }

        if (bestLoop != null)
        {
            polygon = bestLoop;
            return true;
        }

        return false;
    }

    public static InpaintRoiMaskResult? BuildBrushRoiMask(
        IReadOnlyList<PointF> points,
        float diameter,
        Rectangle sourceBounds)
    {
        if (points == null || points.Count == 0 || sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
            return null;

        float half = Math.Max(1f, diameter * 0.5f);
        float minX = points[0].X, maxX = points[0].X;
        float minY = points[0].Y, maxY = points[0].Y;
        for (int i = 1; i < points.Count; i++)
        {
            if (points[i].X < minX) minX = points[i].X;
            if (points[i].X > maxX) maxX = points[i].X;
            if (points[i].Y < minY) minY = points[i].Y;
            if (points[i].Y > maxY) maxY = points[i].Y;
        }

        bool closed = TryDetectClosedLoopPolygon(points, diameter, out PointF[]? loopPoly);
        if (closed && loopPoly != null)
        {
            for (int i = 0; i < loopPoly.Length; i++)
            {
                if (loopPoly[i].X < minX) minX = loopPoly[i].X;
                if (loopPoly[i].X > maxX) maxX = loopPoly[i].X;
                if (loopPoly[i].Y < minY) minY = loopPoly[i].Y;
                if (loopPoly[i].Y > maxY) maxY = loopPoly[i].Y;
            }
        }

        int mLeft = (int)MathF.Floor(minX - half - 2f);
        int mTop = (int)MathF.Floor(minY - half - 2f);
        int mRight = (int)MathF.Ceiling(maxX + half + 2f);
        int mBottom = (int)MathF.Ceiling(maxY + half + 2f);
        Rectangle maskInSource = Rectangle.Intersect(Rectangle.FromLTRB(mLeft, mTop, mRight, mBottom), sourceBounds);
        if (maskInSource.Width <= 0 || maskInSource.Height <= 0) return null;

        Rectangle roiInSource = ComputeContextRoi(maskInSource, sourceBounds);
        Rectangle maskRectInRoi = new(
            maskInSource.X - roiInSource.X,
            maskInSource.Y - roiInSource.Y,
            maskInSource.Width,
            maskInSource.Height);

        using var mat = new Mat(roiInSource.Height, roiInSource.Width, MatType.CV_8UC1, Scalar.Black);
        int thickness = Math.Max(2, (int)MathF.Round(diameter));
        int radius = Math.Max(1, thickness / 2);

        if (points.Count == 1)
        {
            var p = new OpenCvSharp.Point(
                (int)MathF.Round(points[0].X - roiInSource.X),
                (int)MathF.Round(points[0].Y - roiInSource.Y));
            Cv2.Circle(mat, p, radius, Scalar.White, -1, LineTypes.AntiAlias);
        }
        else
        {
            for (int i = 1; i < points.Count; i++)
            {
                var p1 = new OpenCvSharp.Point(
                    (int)MathF.Round(points[i - 1].X - roiInSource.X),
                    (int)MathF.Round(points[i - 1].Y - roiInSource.Y));
                var p2 = new OpenCvSharp.Point(
                    (int)MathF.Round(points[i].X - roiInSource.X),
                    (int)MathF.Round(points[i].Y - roiInSource.Y));
                Cv2.Line(mat, p1, p2, Scalar.White, thickness, LineTypes.AntiAlias);
            }
        }

        if (closed && loopPoly != null && loopPoly.Length >= 3)
        {
            var cvPoly = new OpenCvSharp.Point[loopPoly.Length];
            for (int i = 0; i < loopPoly.Length; i++)
            {
                cvPoly[i] = new OpenCvSharp.Point(
                    (int)MathF.Round(loopPoly[i].X - roiInSource.X),
                    (int)MathF.Round(loopPoly[i].Y - roiInSource.Y));
            }
            Cv2.FillPoly(mat, new[] { cvPoly }, Scalar.White, LineTypes.AntiAlias);
        }

        byte[] maskBytes = CopyAndThresholdMask(mat);
        return new InpaintRoiMaskResult(roiInSource, maskRectInRoi, maskBytes, closed);
    }

    public static InpaintRoiMaskResult? BuildRectangleRoiMask(
        RectangleF rect,
        Rectangle sourceBounds)
    {
        if (sourceBounds.Width <= 0 || sourceBounds.Height <= 0) return null;
        int mLeft = (int)MathF.Floor(Math.Min(rect.Left, rect.Right));
        int mTop = (int)MathF.Floor(Math.Min(rect.Top, rect.Bottom));
        int mRight = (int)MathF.Ceiling(Math.Max(rect.Left, rect.Right));
        int mBottom = (int)MathF.Ceiling(Math.Max(rect.Top, rect.Bottom));
        Rectangle maskInSource = Rectangle.Intersect(Rectangle.FromLTRB(mLeft, mTop, mRight, mBottom), sourceBounds);
        if (maskInSource.Width <= 0 || maskInSource.Height <= 0) return null;

        Rectangle roiInSource = ComputeContextRoi(maskInSource, sourceBounds);
        Rectangle maskRectInRoi = new(
            maskInSource.X - roiInSource.X,
            maskInSource.Y - roiInSource.Y,
            maskInSource.Width,
            maskInSource.Height);

        using var mat = new Mat(roiInSource.Height, roiInSource.Width, MatType.CV_8UC1, Scalar.Black);
        Cv2.Rectangle(mat,
            new OpenCvSharp.Rect(maskRectInRoi.X, maskRectInRoi.Y, maskRectInRoi.Width, maskRectInRoi.Height),
            Scalar.White, -1);

        byte[] maskBytes = CopyAndThresholdMask(mat);
        return new InpaintRoiMaskResult(roiInSource, maskRectInRoi, maskBytes, false);
    }

    private static Rectangle ComputeContextRoi(Rectangle maskInSource, Rectangle sourceBounds)
    {
        int padX = Math.Clamp(Math.Max(128, maskInSource.Width), 128, 512);
        int padY = Math.Clamp(Math.Max(128, maskInSource.Height), 128, 512);
        return Rectangle.Intersect(
            Rectangle.FromLTRB(
                maskInSource.Left - padX,
                maskInSource.Top - padY,
                maskInSource.Right + padX,
                maskInSource.Bottom + padY),
            sourceBounds);
    }

    private static byte[] CopyAndThresholdMask(Mat mat)
    {
        int total = mat.Rows * mat.Cols;
        byte[] bytes = new byte[total];
        if (mat.IsContinuous())
        {
            Marshal.Copy(mat.Data, bytes, 0, total);
        }
        else
        {
            using var cont = mat.Clone();
            Marshal.Copy(cont.Data, bytes, 0, total);
        }
        for (int i = 0; i < total; i++)
            bytes[i] = bytes[i] >= 64 ? (byte)255 : (byte)0;
        return bytes;
    }

    private static List<PointF> Decimate(IReadOnlyList<PointF> points, int maxCount)
    {
        int n = points.Count;
        if (n <= maxCount)
        {
            var copy = new List<PointF>(n);
            for (int i = 0; i < n; i++) copy.Add(points[i]);
            return copy;
        }
        var result = new List<PointF>(maxCount);
        float step = (n - 1f) / (maxCount - 1f);
        for (int i = 0; i < maxCount; i++)
        {
            int idx = Math.Clamp((int)MathF.Round(i * step), 0, n - 1);
            result.Add(points[idx]);
        }
        result[^1] = points[^1];
        return result;
    }

    private static float SignedArea(IReadOnlyList<PointF> poly)
    {
        double sum = 0.0;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            PointF p1 = poly[i];
            PointF p2 = poly[(i + 1) % n];
            sum += (double)p1.X * p2.Y - (double)p2.X * p1.Y;
        }
        return (float)(sum * 0.5);
    }

    private static bool TrySegmentIntersect(PointF p1, PointF p2, PointF q1, PointF q2, out PointF hit)
    {
        hit = default;
        double rX = p2.X - p1.X, rY = p2.Y - p1.Y;
        double sX = q2.X - q1.X, sY = q2.Y - q1.Y;
        double denom = rX * sY - rY * sX;
        if (Math.Abs(denom) < 1e-6) return false;

        double qpX = q1.X - p1.X, qpY = q1.Y - p1.Y;
        double t = (qpX * sY - qpY * sX) / denom;
        double u = (qpX * rY - qpY * rX) / denom;
        if (t < 0.0 || t > 1.0 || u < 0.0 || u > 1.0) return false;

        hit = new PointF((float)(p1.X + t * rX), (float)(p1.Y + t * rY));
        return true;
    }
}
