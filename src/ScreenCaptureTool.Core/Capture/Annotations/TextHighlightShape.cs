using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>
/// 文字高亮的一条连续行段（水平矩形框 + 可选 4 点倾斜多边形）。
/// 坐标采用内容坐标系（物理像素）。
/// </summary>
public sealed class TextHighlightRun
{
    public TextHighlightRun(RectangleF bounds, PointF[]? polygon = null, float skewAngleDeg = 0.0f)
    {
        Bounds = bounds;
        Polygon = polygon is { Length: >= 3 } ? (PointF[])polygon.Clone() : null;
        SkewAngleDeg = skewAngleDeg;
    }

    public RectangleF Bounds { get; }

    /// <summary>可选旋转/倾斜四点多边形（顺时针：左上、右上、右下、左下）。为空时回退 <see cref="Bounds"/>。</summary>
    public PointF[]? Polygon { get; }

    /// <summary>行文本自身倾斜角（度，0 表示水平）。</summary>
    public float SkewAngleDeg { get; }

    public TextHighlightRun Clone()
    {
        return new TextHighlightRun(Bounds, Polygon, SkewAngleDeg);
    }

    public TextHighlightRun Translate(float dx, float dy)
    {
        if (dx == 0.0f && dy == 0.0f) return this;

        RectangleF movedBounds = new(Bounds.X + dx, Bounds.Y + dy, Bounds.Width, Bounds.Height);
        PointF[]? movedPoly = null;
        if (Polygon != null)
        {
            movedPoly = new PointF[Polygon.Length];
            for (int i = 0; i < Polygon.Length; i++)
                movedPoly[i] = new PointF(Polygon[i].X + dx, Polygon[i].Y + dy);
        }
        return new TextHighlightRun(movedBounds, movedPoly, SkewAngleDeg);
    }

    /// <summary>获取未加荧光笔斜切/圆头外扩前的基础外接框。</summary>
    public RectangleF GetBaseBounds()
    {
        if (Polygon == null || Polygon.Length == 0) return Bounds;

        float minX = Polygon[0].X;
        float minY = Polygon[0].Y;
        float maxX = Polygon[0].X;
        float maxY = Polygon[0].Y;
        for (int i = 1; i < Polygon.Length; i++)
        {
            PointF p = Polygon[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        return RectangleF.FromLTRB(minX, minY, maxX, maxY);
    }
}

/// <summary>
/// OCR 文字高亮标注：由一条或多条文字行段组成，支持独立控制
/// 高亮底色（开关/颜色/透明度）、独立文字改色（null = 保持原字色）、以及笔尖形态（斜头矩形 / 圆形）。
/// </summary>
public sealed class TextHighlightShape : AnnotationShape
{
    private readonly TextHighlightRun[] _runs;

    public TextHighlightShape(
        IEnumerable<TextHighlightRun> runs,
        string text,
        bool hasHighlightFill,
        Color highlightColor,
        float highlightOpacity,
        Color? textColor = null,
        HighlighterTipShape tipShape = HighlighterTipShape.Chisel,
        Guid id = default)
        : base(id)
    {
        _runs = runs?.Where(r => r != null).Select(r => r.Clone()).ToArray() ?? Array.Empty<TextHighlightRun>();
        Text = text ?? string.Empty;
        HasHighlightFill = hasHighlightFill;
        HighlightColor = highlightColor;
        HighlightOpacity = Math.Clamp(highlightOpacity, 0.0f, 1.0f);
        TextColor = textColor;
        TipShape = tipShape;
    }

    public override AnnotationShapeKind Kind => AnnotationShapeKind.TextHighlight;

    public IReadOnlyList<TextHighlightRun> Runs => _runs;

    public string Text { get; }

    public bool HasHighlightFill { get; }

    public Color HighlightColor { get; }

    /// <summary>高亮底色不透明度 0..1。</summary>
    public float HighlightOpacity { get; }

    /// <summary>独立文字改色；null 表示保留原图文字颜色。</summary>
    public Color? TextColor { get; }

    public HighlighterTipShape TipShape { get; }

    /// <summary>所有条带含斜切/圆头/抗锯齿余量的外接框（物理像素）。</summary>
    public override RectangleF Bounds
    {
        get
        {
            if (_runs.Length == 0) return RectangleF.Empty;

            bool hasAny = false;
            float minX = 0.0f, minY = 0.0f, maxX = 0.0f, maxY = 0.0f;
            for (int i = 0; i < _runs.Length; i++)
            {
                TextHighlightRun run = _runs[i];
                RectangleF r = run.GetBaseBounds();
                if (r.Width <= 0.0f || r.Height <= 0.0f) continue;

                float padX = TextHighlightRenderer.GetRunSupportPaddingX(r.Height, TipShape);
                float padY = TextHighlightRenderer.GetRunSupportPaddingY();
                float l = r.Left - padX;
                float t = r.Top - padY;
                float rt = r.Right + padX;
                float b = r.Bottom + padY;

                if (!hasAny)
                {
                    minX = l; minY = t; maxX = rt; maxY = b;
                    hasAny = true;
                }
                else
                {
                    if (l < minX) minX = l;
                    if (t < minY) minY = t;
                    if (rt > maxX) maxX = rt;
                    if (b > maxY) maxY = b;
                }
            }

            return hasAny ? RectangleF.FromLTRB(minX, minY, maxX, maxY) : RectangleF.Empty;
        }
    }

    public override AnnotationShape Clone()
    {
        return new TextHighlightShape(
            _runs,
            Text,
            HasHighlightFill,
            HighlightColor,
            HighlightOpacity,
            TextColor,
            TipShape,
            Id);
    }

    public TextHighlightShape Translate(float dx, float dy)
    {
        if (dx == 0.0f && dy == 0.0f) return this;

        var moved = new TextHighlightRun[_runs.Length];
        for (int i = 0; i < _runs.Length; i++)
            moved[i] = _runs[i].Translate(dx, dy);

        return new TextHighlightShape(
            moved,
            Text,
            HasHighlightFill,
            HighlightColor,
            HighlightOpacity,
            TextColor,
            TipShape,
            Id);
    }

    public TextHighlightShape WithHighlight(bool hasFill, Color color, float opacity)
    {
        return new TextHighlightShape(
            _runs,
            Text,
            hasFill,
            color,
            Math.Clamp(opacity, 0.0f, 1.0f),
            TextColor,
            TipShape,
            Id);
    }

    public TextHighlightShape WithTextColor(Color? textColor)
    {
        return new TextHighlightShape(
            _runs,
            Text,
            HasHighlightFill,
            HighlightColor,
            HighlightOpacity,
            textColor,
            TipShape,
            Id);
    }

    public TextHighlightShape WithTipShape(HighlighterTipShape tipShape)
    {
        return new TextHighlightShape(
            _runs,
            Text,
            HasHighlightFill,
            HighlightColor,
            HighlightOpacity,
            TextColor,
            tipShape,
            Id);
    }
}
