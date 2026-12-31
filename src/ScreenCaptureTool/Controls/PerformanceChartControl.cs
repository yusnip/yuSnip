using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ScreenCaptureTool.Controls;

/// <summary>
/// 轻量双曲线实时诊断图表控件（纯 DrawingContext 自绘，NativeAOT 友好，零第三方依赖）。
/// 支持主/次两条独立 Y 轴序列、参考阈值虚线以及垂直事件标记线。
/// </summary>
internal sealed class PerformanceChartControl : Control
{
    internal readonly record struct EventMarker(int SampleIndex, Color Color, string Tag);

    private static readonly Typeface MonoTypeface = new("Consolas");
    private static readonly IBrush WellBrush = new SolidColorBrush(Color.Parse("#660E1015"));
    private static readonly Pen WellBorderPen = new(new SolidColorBrush(Color.Parse("#26FFFFFF")), 1);
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.Parse("#1FFFFFFF")), 1, new DashStyle([3, 3], 0));
    private static readonly IBrush LabelMutedBrush = new SolidColorBrush(Color.Parse("#A8FFFFFF"));

    private double[] _primaryValues = [];
    private double[] _secondaryValues = [];
    private EventMarker[] _markers = [];

    private string _primaryLabel = "";
    private string _primaryUnit = "";
    private Color _primaryColor = Color.Parse("#22C55E");
    private double _primaryMinMax = 60;
    private double _primaryLiveValue;

    private string _secondaryLabel = "";
    private string _secondaryUnit = "";
    private Color _secondaryColor = Color.Parse("#F59E0B");
    private double _secondaryMinMax = 33.3;
    private double _secondaryLiveValue;

    private double? _thresholdPrimary;
    private string _thresholdLabel = "";
    private Color _thresholdColor = Color.Parse("#80EF4444");
    private int _maxVisiblePoints = 120;

    public PerformanceChartControl()
    {
        ClipToBounds = true;
    }

    public void ConfigureSeries(
        string primaryLabel, string primaryUnit, Color primaryColor, double primaryMinMax,
        string secondaryLabel, string secondaryUnit, Color secondaryColor, double secondaryMinMax,
        double? thresholdPrimary = null, string thresholdLabel = "")
    {
        _primaryLabel = primaryLabel;
        _primaryUnit = primaryUnit;
        _primaryColor = primaryColor;
        _primaryMinMax = Math.Max(1.0, primaryMinMax);
        _secondaryLabel = secondaryLabel;
        _secondaryUnit = secondaryUnit;
        _secondaryColor = secondaryColor;
        _secondaryMinMax = Math.Max(0.1, secondaryMinMax);
        _thresholdPrimary = thresholdPrimary;
        _thresholdLabel = thresholdLabel;
    }

    public void UpdateData(
        double[] primaryValues,
        double primaryLiveValue,
        double[] secondaryValues,
        double secondaryLiveValue,
        EventMarker[] markers,
        int maxVisiblePoints = 120)
    {
        _primaryValues = primaryValues;
        _primaryLiveValue = primaryLiveValue;
        _secondaryValues = secondaryValues;
        _secondaryLiveValue = secondaryLiveValue;
        _markers = markers;
        _maxVisiblePoints = Math.Max(10, maxVisiblePoints);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w < 40 || h < 36) return;

        var wellRect = new Rect(0.5, 0.5, w - 1, h - 1);
        context.DrawRectangle(WellBrush, WellBorderPen, wellRect, 6, 6);

        const double headerH = 18;
        const double padL = 6;
        const double padR = 6;
        const double padB = 4;
        double plotX = padL;
        double plotY = headerH + 2;
        double plotW = Math.Max(1, w - padL - padR);
        double plotH = Math.Max(1, h - plotY - padB);

        // 水平参考网格线（顶部、中部、底部）
        for (int i = 0; i <= 2; i++)
        {
            double gy = plotY + plotH * (i / 2.0);
            context.DrawLine(GridPen, new Point(plotX, gy), new Point(plotX + plotW, gy));
        }

        double primaryMax = ComputeScaleMax(_primaryValues, _primaryMinMax);
        double secondaryMax = ComputeScaleMax(_secondaryValues, _secondaryMinMax);

        // 主轴阈值参考线
        if (_thresholdPrimary.HasValue && _thresholdPrimary.Value > 0 && _thresholdPrimary.Value < primaryMax)
        {
            double ty = plotY + plotH * (1.0 - _thresholdPrimary.Value / primaryMax);
            var thPen = new Pen(new SolidColorBrush(_thresholdColor), 1, new DashStyle([4, 3], 0));
            context.DrawLine(thPen, new Point(plotX, ty), new Point(plotX + plotW, ty));
            if (!string.IsNullOrEmpty(_thresholdLabel))
            {
                var thFt = new FormattedText(_thresholdLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    MonoTypeface, 9, new SolidColorBrush(_thresholdColor));
                context.DrawText(thFt, new Point(plotX + 2, Math.Max(plotY, ty - 11)));
            }
        }

        int n = Math.Max(_primaryValues.Length, _secondaryValues.Length);
        int capacity = Math.Max(_maxVisiblePoints, n);
        int offsetSlots = Math.Max(0, capacity - n);

        // 垂直事件标记线
        if (_markers.Length > 0 && capacity > 1)
        {
            for (int i = 0; i < _markers.Length; i++)
            {
                var m = _markers[i];
                if (m.SampleIndex < 0 || m.SampleIndex >= n) continue;
                double mx = plotX + plotW * ((offsetSlots + m.SampleIndex) / (double)(capacity - 1));
                var mBrush = new SolidColorBrush(m.Color);
                var mPen = new Pen(new SolidColorBrush(Color.FromArgb(0x88, m.Color.R, m.Color.G, m.Color.B)), 1);
                context.DrawLine(mPen, new Point(mx, plotY), new Point(mx, plotY + plotH));
                context.DrawEllipse(mBrush, null, new Point(mx, plotY + 2), 2.2, 2.2);
            }
        }

        // 次曲线（先画，避免盖住主曲线）
        DrawSeries(context, _secondaryValues, secondaryMax, _secondaryColor,
            plotX, plotY, plotW, plotH, capacity, offsetSlots, fillArea: false, strokeThickness: 1.25);

        // 主曲线（带柔和面积填充）
        DrawSeries(context, _primaryValues, primaryMax, _primaryColor,
            plotX, plotY, plotW, plotH, capacity, offsetSlots, fillArea: true, strokeThickness: 1.5);

        // 顶部图例与量程
        var pBrush = new SolidColorBrush(_primaryColor);
        var sBrush = new SolidColorBrush(_secondaryColor);
        double lx = 8;
        context.DrawEllipse(pBrush, null, new Point(lx + 3, 9.5), 3, 3);
        lx += 9;
        string pText = $"{_primaryLabel} {FormatVal(_primaryLiveValue, _primaryUnit)}";
        var pFt = new FormattedText(pText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            MonoTypeface, 10, pBrush);
        context.DrawText(pFt, new Point(lx, 3));
        lx += pFt.Width + 10;

        if (!string.IsNullOrEmpty(_secondaryLabel))
        {
            context.DrawEllipse(sBrush, null, new Point(lx + 3, 9.5), 3, 3);
            lx += 9;
            string sText = $"{_secondaryLabel} {FormatVal(_secondaryLiveValue, _secondaryUnit)}";
            var sFt = new FormattedText(sText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                MonoTypeface, 10, sBrush);
            context.DrawText(sFt, new Point(lx, 3));
        }

        string scaleText = $"max {primaryMax:0.#}{_primaryUnit}";
        if (!string.IsNullOrEmpty(_secondaryUnit))
            scaleText += $" | {secondaryMax:0.#}{_secondaryUnit}";
        var scFt = new FormattedText(scaleText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            MonoTypeface, 9.5, LabelMutedBrush);
        if (w - scFt.Width - 8 > lx + 20)
            context.DrawText(scFt, new Point(w - scFt.Width - 8, 3.5));
    }

    private static double ComputeScaleMax(double[] values, double minMax)
    {
        double max = minMax;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] > max) max = values[i];
        }
        return max * 1.1;
    }

    private static string FormatVal(double value, string unit)
    {
        if (unit == "ms") return value >= 10 ? $"{value:F1}{unit}" : $"{value:F2}{unit}";
        return $"{value:F0}{unit}";
    }

    private static void DrawSeries(
        DrawingContext context,
        double[] values,
        double scaleMax,
        Color color,
        double plotX,
        double plotY,
        double plotW,
        double plotH,
        int capacity,
        int offsetSlots,
        bool fillArea,
        double strokeThickness)
    {
        if (values.Length < 2 || capacity < 2 || scaleMax <= 0) return;

        var lineGeo = new StreamGeometry();
        StreamGeometry? areaGeo = fillArea ? new StreamGeometry() : null;

        double firstX = 0;
        double lastX = 0;
        double baseY = plotY + plotH;

        using (var lc = lineGeo.Open())
        {
            for (int i = 0; i < values.Length; i++)
            {
                double x = plotX + plotW * ((offsetSlots + i) / (double)(capacity - 1));
                double norm = Math.Clamp(values[i] / scaleMax, 0.0, 1.0);
                double y = plotY + plotH * (1.0 - norm);
                var pt = new Point(x, y);
                if (i == 0)
                {
                    firstX = x;
                    lc.BeginFigure(pt, false);
                }
                else
                {
                    lc.LineTo(pt);
                }
                lastX = x;
            }
            lc.EndFigure(false);
        }

        if (areaGeo != null)
        {
            using var ac = areaGeo.Open();
            ac.BeginFigure(new Point(firstX, baseY), true);
            for (int i = 0; i < values.Length; i++)
            {
                double x = plotX + plotW * ((offsetSlots + i) / (double)(capacity - 1));
                double norm = Math.Clamp(values[i] / scaleMax, 0.0, 1.0);
                double y = plotY + plotH * (1.0 - norm);
                ac.LineTo(new Point(x, y));
            }
            ac.LineTo(new Point(lastX, baseY));
            ac.EndFigure(true);

            var fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x48, color.R, color.G, color.B), 0),
                    new GradientStop(Color.FromArgb(0x04, color.R, color.G, color.B), 1),
                }
            };
            context.DrawGeometry(fill, null, areaGeo);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(color), strokeThickness), lineGeo);
    }
}
