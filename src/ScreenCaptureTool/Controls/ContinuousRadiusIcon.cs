using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;

namespace ScreenCaptureTool.Controls;

/// <summary>
/// 选区参数条的连续曲率圆角可变图标：遵循 <see cref="ContinuousCorners"/> 的 G2 连续曲率，
/// 随 <see cref="CornerLength"/> 从直角平滑弯成圆弧。
/// </summary>
public sealed class ContinuousRadiusIcon : Control
{
    public static readonly StyledProperty<double> CornerLengthProperty =
        AvaloniaProperty.Register<ContinuousRadiusIcon, double>(nameof(CornerLength));

    public static readonly StyledProperty<IBrush?> StrokeBrushProperty =
        AvaloniaProperty.Register<ContinuousRadiusIcon, IBrush?>(nameof(StrokeBrush));

    public static readonly StyledProperty<IBrush?> GhostBrushProperty =
        AvaloniaProperty.Register<ContinuousRadiusIcon, IBrush?>(
            nameof(GhostBrush), new SolidColorBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)));

    static ContinuousRadiusIcon()
    {
        AffectsRender<ContinuousRadiusIcon>(CornerLengthProperty, StrokeBrushProperty, GhostBrushProperty);
    }

    public ContinuousRadiusIcon()
    {
        Width = 16;
        Height = 16;
        IsHitTestVisible = false;
        RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = CornerLengthProperty,
                Duration = TimeSpan.FromMilliseconds(140),
                Easing = new CubicEaseOut(),
            },
        };
    }

    public double CornerLength
    {
        get => GetValue(CornerLengthProperty);
        set => SetValue(CornerLengthProperty, value);
    }

    public IBrush? StrokeBrush
    {
        get => GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    public IBrush? GhostBrush
    {
        get => GetValue(GhostBrushProperty);
        set => SetValue(GhostBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double r = Math.Clamp(CornerLength, 0, 9.5);
        IBrush? ghostBrush = GhostBrush;
        if (ghostBrush != null)
        {
            var ghostRect = new Rect(2, 2, 12, 12);
            double ghostR = Math.Max(1.5, r * 0.6);
            var ghostGeo = ContinuousCorners.Create(ghostRect, new CornerRadius(ghostR));
            var ghostPen = new Pen(ghostBrush, 1.0, DashStyle.Dash);
            context.DrawGeometry(null, ghostPen, ghostGeo);
        }

        IBrush strokeBrush = StrokeBrush ?? Brushes.White;
        var cornerGeo = new StreamGeometry();
        using (var ctx = cornerGeo.Open())
        {
            ctx.BeginFigure(new Point(2, 13.5), false);
            if (r > 0.05)
            {
                ctx.LineTo(new Point(2, 2 + r));
                ContinuousCorners.Corner(ctx, new Point(2, 2 + r), new Vector(0, -1), new Vector(1, 0), r);
            }
            else
            {
                ctx.LineTo(new Point(2, 2));
            }
            ctx.LineTo(new Point(13.5, 2));
            ctx.EndFigure(false);
        }

        var pen = new Pen(strokeBrush, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, pen, cornerGeo);
    }
}
