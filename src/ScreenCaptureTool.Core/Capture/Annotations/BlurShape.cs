using System;
using System.Collections.Generic;
using System.Drawing;

namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>模糊/马赛克手势模式：默认矩形框选，可选画笔涂抹。</summary>
public enum BlurGestureMode
{
    Rectangle = 0,
    Brush = 1,
}

/// <summary>
/// 模糊/马赛克区域标注。Rect 使用截图/屏幕物理像素坐标。
/// 若 <see cref="IsBrushStroke"/> 为真，表示画笔涂抹轨迹（以 <see cref="StrokePoints"/> 和 <see cref="StrokeDiameter"/> 定义）。
/// </summary>
public sealed class BlurShape : AnnotationShape
{
    public BlurShape(RectangleF rect, BlurMode mode, int uiLevel, Guid id = default)
        : base(id)
    {
        Rect = Normalize(rect);
        Mode = mode;
        UiLevel = BlurIntensityMapper.ClampUiLevel(uiLevel);
        Intensity = BlurIntensityMapper.UiToPhysical(UiLevel);
        MosaicBlockSize = BlurIntensityMapper.UiLevelToMosaicBlockSize(UiLevel);
        StrokePoints = null;
        StrokeDiameter = 0f;
    }

    public BlurShape(IReadOnlyList<PointF> strokePoints, float strokeDiameter, BlurMode mode, int uiLevel, Guid id = default)
        : base(id)
    {
        if (strokePoints == null || strokePoints.Count == 0)
            throw new ArgumentException("strokePoints 不能为空", nameof(strokePoints));

        var copy = new PointF[strokePoints.Count];
        float minX = strokePoints[0].X, maxX = strokePoints[0].X;
        float minY = strokePoints[0].Y, maxY = strokePoints[0].Y;
        for (int i = 0; i < strokePoints.Count; i++)
        {
            PointF p = strokePoints[i];
            copy[i] = p;
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        StrokePoints = copy;
        StrokeDiameter = Math.Max(2f, strokeDiameter);
        float pad = StrokeDiameter * 0.5f + 1f;
        Rect = RectangleF.FromLTRB(minX - pad, minY - pad, maxX + pad, maxY + pad);
        Mode = mode;
        UiLevel = BlurIntensityMapper.ClampUiLevel(uiLevel);
        Intensity = BlurIntensityMapper.UiToPhysical(UiLevel);
        MosaicBlockSize = BlurIntensityMapper.UiLevelToMosaicBlockSize(UiLevel);
    }

    public override AnnotationShapeKind Kind => AnnotationShapeKind.Blur;

    public RectangleF Rect { get; }

    public BlurMode Mode { get; }

    public int UiLevel { get; }

    public double Intensity { get; }

    public int MosaicBlockSize { get; }

    public PointF[]? StrokePoints { get; }

    public float StrokeDiameter { get; }

    public bool IsBrushStroke => StrokePoints is { Length: > 0 };

    public override RectangleF Bounds => Rect;

    public BlurShape WithRect(RectangleF rect)
    {
        if (IsBrushStroke)
        {
            float dx = rect.X - Rect.X;
            float dy = rect.Y - Rect.Y;
            var shifted = new PointF[StrokePoints!.Length];
            for (int i = 0; i < StrokePoints.Length; i++)
                shifted[i] = new PointF(StrokePoints[i].X + dx, StrokePoints[i].Y + dy);
            return new BlurShape(shifted, StrokeDiameter, Mode, UiLevel, Id);
        }
        return new BlurShape(rect, Mode, UiLevel, Id);
    }

    public BlurShape WithMode(BlurMode mode)
    {
        return IsBrushStroke
            ? new BlurShape(StrokePoints!, StrokeDiameter, mode, UiLevel, Id)
            : new BlurShape(Rect, mode, UiLevel, Id);
    }

    public BlurShape WithUiLevel(int uiLevel)
    {
        return IsBrushStroke
            ? new BlurShape(StrokePoints!, StrokeDiameter, Mode, uiLevel, Id)
            : new BlurShape(Rect, Mode, uiLevel, Id);
    }

    public override AnnotationShape Clone()
    {
        return IsBrushStroke
            ? new BlurShape(StrokePoints!, StrokeDiameter, Mode, UiLevel, Id)
            : new BlurShape(Rect, Mode, UiLevel, Id);
    }

    private static RectangleF Normalize(RectangleF rect)
    {
        float left = Math.Min(rect.Left, rect.Right);
        float top = Math.Min(rect.Top, rect.Bottom);
        float right = Math.Max(rect.Left, rect.Right);
        float bottom = Math.Max(rect.Top, rect.Bottom);
        return RectangleF.FromLTRB(left, top, right, bottom);
    }
}
