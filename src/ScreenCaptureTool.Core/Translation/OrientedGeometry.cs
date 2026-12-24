using System;
using System.Collections.Generic;
using System.Drawing;
using ScreenCaptureTool.Core.Capture;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 2D 旋转局部坐标系（OBB）几何工具：统一 OCR 段落切分、文本块聚类、外包框计算、
/// Skia 旋转排版与高亮多边形回写的角度口径与坐标变换（100% NativeAOT 安全）。
/// </summary>
public static class OrientedGeometry
{
    /// <summary>最小有效倾角阈值（度）；低于此值视作水平/垂直，避免无意义的亚像素旋转。</summary>
    public const float MinTiltAngleDeg = 1.5f;

    /// <summary>局部坐标系包围范围（相对于给定原点与倾角）。</summary>
    public readonly record struct LocalSpan(float MinU, float MaxU, float MinV, float MaxV)
    {
        public float Width => MaxU - MinU;
        public float Height => MaxV - MinV;
        public float CenterU => (MinU + MaxU) * 0.5f;
        public float CenterV => (MinV + MaxV) * 0.5f;
    }

    /// <summary>将角度归一化到 (-90, 90] 度区间。</summary>
    public static float NormalizeAngle(float deg)
    {
        while (deg > 90f) deg -= 180f;
        while (deg <= -90f) deg += 180f;
        return deg;
    }

    /// <summary>
    /// 从 4 顶点 OCR 多边形估算原始倾角（不去死区），采用顶边与底边加权平均抗单边抖动。
    /// 返回值夹在 [-45, 45] 度。
    /// </summary>
    public static float EstimateRawAngleDeg(PointF[]? poly, bool isVertical)
    {
        if (poly == null || poly.Length < 4) return 0f;

        if (isVertical)
        {
            float ldx = poly[3].X - poly[0].X, ldy = poly[3].Y - poly[0].Y;
            float rdx = poly[2].X - poly[1].X, rdy = poly[2].Y - poly[1].Y;
            float l2 = ldx * ldx + ldy * ldy;
            float r2 = rdx * rdx + rdy * rdy;
            if (l2 < 16f && r2 < 16f) return 0f;

            float deg;
            if (l2 >= 16f && r2 >= 16f)
            {
                float aL = NormalizeAngle(MathF.Atan2(ldy, ldx) * (180f / MathF.PI) - 90f);
                float aR = NormalizeAngle(MathF.Atan2(rdy, rdx) * (180f / MathF.PI) - 90f);
                deg = MathF.Abs(aL - aR) <= 15f
                    ? NormalizeAngle(MathF.Atan2(ldy + rdy, ldx + rdx) * (180f / MathF.PI) - 90f)
                    : (l2 >= r2 ? aL : aR);
            }
            else
            {
                float dx = l2 >= r2 ? ldx : rdx;
                float dy = l2 >= r2 ? ldy : rdy;
                deg = NormalizeAngle(MathF.Atan2(dy, dx) * (180f / MathF.PI) - 90f);
            }
            return Math.Clamp(deg, -45f, 45f);
        }

        float tdx = poly[1].X - poly[0].X, tdy = poly[1].Y - poly[0].Y;
        float bdx = poly[2].X - poly[3].X, bdy = poly[2].Y - poly[3].Y;
        float t2 = tdx * tdx + tdy * tdy;
        float b2 = bdx * bdx + bdy * bdy;
        if (t2 < 16f && b2 < 16f) return 0f;

        float angle;
        if (t2 >= 16f && b2 >= 16f)
        {
            float aTop = NormalizeAngle(MathF.Atan2(tdy, tdx) * (180f / MathF.PI));
            float aBot = NormalizeAngle(MathF.Atan2(bdy, bdx) * (180f / MathF.PI));
            angle = MathF.Abs(aTop - aBot) <= 15f
                ? NormalizeAngle(MathF.Atan2(tdy + bdy, tdx + bdx) * (180f / MathF.PI))
                : (t2 >= b2 ? aTop : aBot);
        }
        else
        {
            float dx = t2 >= b2 ? tdx : bdx;
            float dy = t2 >= b2 ? tdy : bdy;
            angle = NormalizeAngle(MathF.Atan2(dy, dx) * (180f / MathF.PI));
        }

        return Math.Clamp(angle, -45f, 45f);
    }

    /// <summary>估算带死区过滤的倾角（绝对值低于 <see cref="MinTiltAngleDeg"/> 归零）。</summary>
    public static float EstimateAngleDeg(PointF[]? poly, bool isVertical)
    {
        float raw = EstimateRawAngleDeg(poly, isVertical);
        return MathF.Abs(raw) < MinTiltAngleDeg ? 0f : raw;
    }

    /// <summary>测量 4 顶点多边形真实未旋转边长（防止倾斜导致 AABB 高度虚高）。</summary>
    public static (float Width, float Height) MeasurePolygonSize(PointF[]? poly, RectangleF fallback, bool isVertical)
    {
        if (poly == null || poly.Length < 4)
            return (fallback.Width, fallback.Height);

        static float EdgeLen(PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            return MathF.Sqrt(dx * dx + dy * dy);
        }

        float w = (EdgeLen(poly[0], poly[1]) + EdgeLen(poly[3], poly[2])) * 0.5f;
        float h = (EdgeLen(poly[0], poly[3]) + EdgeLen(poly[1], poly[2])) * 0.5f;
        if (w < 3f || h < 3f)
            return (fallback.Width, fallback.Height);

        return isVertical && w > h ? (h, w) : (w, h);
    }

    /// <summary>测量多边形真实未旋转尺寸与质心。</summary>
    public static (float Width, float Height, float CenterX, float CenterY) MeasurePolygonDimensions(
        PointF[]? poly, RectangleF fallback, bool isVertical)
    {
        if (poly == null || poly.Length < 4)
            return (fallback.Width, fallback.Height, fallback.Left + fallback.Width * 0.5f, fallback.Top + fallback.Height * 0.5f);

        var (w, h) = MeasurePolygonSize(poly, fallback, isVertical);
        float cx = (poly[0].X + poly[1].X + poly[2].X + poly[3].X) * 0.25f;
        float cy = (poly[0].Y + poly[1].Y + poly[2].Y + poly[3].Y) * 0.25f;
        return (w, h, cx, cy);
    }

    /// <summary>将单个图像点绕枢轴顺时针旋转 angleDeg 度。</summary>
    public static PointF RotatePoint(PointF p, float pivotX, float pivotY, float angleDeg)
    {
        if (MathF.Abs(angleDeg) < 0.001f) return p;
        float rad = angleDeg * (MathF.PI / 180f);
        float cos = MathF.Cos(rad);
        float sin = MathF.Sin(rad);
        float dx = p.X - pivotX;
        float dy = p.Y - pivotY;
        return new PointF(
            pivotX + dx * cos - dy * sin,
            pivotY + dx * sin + dy * cos);
    }

    /// <summary>将多边形（缺失时退化为 fallback 矩形四角）投影到绕 (originX, originY) 逆旋转 angleDeg 后的局部坐标系。</summary>
    public static LocalSpan ProjectToLocal(PointF[]? poly, RectangleF fallback, float originX, float originY, float angleDeg)
    {
        float rad = -angleDeg * (MathF.PI / 180f);
        float cos = MathF.Cos(rad);
        float sin = MathF.Sin(rad);

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;

        if (poly != null && poly.Length >= 3)
        {
            for (int i = 0; i < poly.Length; i++)
            {
                float dx = poly[i].X - originX;
                float dy = poly[i].Y - originY;
                float u = dx * cos - dy * sin;
                float v = dx * sin + dy * cos;
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }
        }
        else
        {
            Span<float> xs = stackalloc float[4] { fallback.Left, fallback.Right, fallback.Right, fallback.Left };
            Span<float> ys = stackalloc float[4] { fallback.Top, fallback.Top, fallback.Bottom, fallback.Bottom };
            for (int i = 0; i < 4; i++)
            {
                float dx = xs[i] - originX;
                float dy = ys[i] - originY;
                float u = dx * cos - dy * sin;
                float v = dx * sin + dy * cos;
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }
        }

        return new LocalSpan(minU, maxU, minV, maxV);
    }

    /// <summary>将多个 OCR 行框的多边形投影至共同的旋转局部坐标系，生成精确居中未旋转尺寸矩形（OBB）。</summary>
    public static RectangleF ComputeOrientedBounds(IReadOnlyList<OcrLineRegion> lines, float angleDeg)
    {
        if (lines == null || lines.Count == 0) return RectangleF.Empty;

        if (MathF.Abs(angleDeg) < MinTiltAngleDeg)
        {
            RectangleF union = lines[0].Bounds;
            for (int i = 1; i < lines.Count; i++)
                union = RectangleF.Union(union, lines[i].Bounds);
            return union;
        }

        double sumX = 0, sumY = 0;
        int count = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            var poly = lines[i].Polygon;
            if (poly != null && poly.Length >= 3)
            {
                for (int k = 0; k < poly.Length; k++) { sumX += poly[k].X; sumY += poly[k].Y; count++; }
            }
            else
            {
                var b = lines[i].Bounds;
                sumX += b.Left + b.Width * 0.5f;
                sumY += b.Top + b.Height * 0.5f;
                count++;
            }
        }
        float ox = count > 0 ? (float)(sumX / count) : 0f;
        float oy = count > 0 ? (float)(sumY / count) : 0f;

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        for (int i = 0; i < lines.Count; i++)
        {
            var span = ProjectToLocal(lines[i].Polygon, lines[i].Bounds, ox, oy, angleDeg);
            if (span.MinU < minU) minU = span.MinU;
            if (span.MaxU > maxU) maxU = span.MaxU;
            if (span.MinV < minV) minV = span.MinV;
            if (span.MaxV > maxV) maxV = span.MaxV;
        }

        float w = MathF.Max(1f, maxU - minU);
        float h = MathF.Max(1f, maxV - minV);
        float cu = (minU + maxU) * 0.5f;
        float cv = (minV + maxV) * 0.5f;

        var center = RotatePoint(new PointF(ox + cu, oy + cv), ox, oy, angleDeg);
        return new RectangleF(center.X - w * 0.5f, center.Y - h * 0.5f, w, h);
    }

    /// <summary>将未旋转矩形绕指定枢轴旋转为图像空间的 4 顶点多边形 [TL, TR, BR, BL]。</summary>
    public static PointF[] RectToRotatedPolygon(RectangleF rect, float pivotX, float pivotY, float angleDeg)
    {
        var tl = new PointF(rect.Left, rect.Top);
        var tr = new PointF(rect.Right, rect.Top);
        var br = new PointF(rect.Right, rect.Bottom);
        var bl = new PointF(rect.Left, rect.Bottom);
        if (MathF.Abs(angleDeg) < 0.001f)
            return new[] { tl, tr, br, bl };
        return new[]
        {
            RotatePoint(tl, pivotX, pivotY, angleDeg),
            RotatePoint(tr, pivotX, pivotY, angleDeg),
            RotatePoint(br, pivotX, pivotY, angleDeg),
            RotatePoint(bl, pivotX, pivotY, angleDeg),
        };
    }

    /// <summary>计算多边形的紧密轴对齐包围盒。</summary>
    public static RectangleF PolygonBounds(PointF[] poly)
    {
        if (poly == null || poly.Length == 0) return RectangleF.Empty;
        float minX = poly[0].X, maxX = poly[0].X;
        float minY = poly[0].Y, maxY = poly[0].Y;
        for (int i = 1; i < poly.Length; i++)
        {
            if (poly[i].X < minX) minX = poly[i].X;
            if (poly[i].X > maxX) maxX = poly[i].X;
            if (poly[i].Y < minY) minY = poly[i].Y;
            if (poly[i].Y > maxY) maxY = poly[i].Y;
        }
        return RectangleF.FromLTRB(minX, minY, maxX, maxY);
    }

    /// <summary>判断某一点在旋转后的局部坐标系中是否落在矩形（含容差）内。</summary>
    public static bool IsPointInRotatedRect(float px, float py, PointF[]? poly, RectangleF fallback, float angleDeg, float pad)
    {
        if (poly == null || poly.Length < 4 || MathF.Abs(angleDeg) < MinTiltAngleDeg)
        {
            return px >= fallback.Left - pad && px <= fallback.Right + pad
                && py >= fallback.Top - pad && py <= fallback.Bottom + pad;
        }
        float cx = (poly[0].X + poly[1].X + poly[2].X + poly[3].X) * 0.25f;
        float cy = (poly[0].Y + poly[1].Y + poly[2].Y + poly[3].Y) * 0.25f;
        var span = ProjectToLocal(poly, fallback, cx, cy, angleDeg);
        var pt = RotatePoint(new PointF(px, py), cx, cy, -angleDeg);
        float lu = pt.X - cx;
        float lv = pt.Y - cy;
        return lu >= span.MinU - pad && lu <= span.MaxU + pad
            && lv >= span.MinV - pad && lv <= span.MaxV + pad;
    }
}
