using System;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;

namespace ScreenCaptureTool.Controls;

/// <summary>截图和贴图共用的标注粗细胶囊（聚光灯同款彩色可缩放圆点 + 数值，支持滚轮调节）。</summary>
public partial class StrokeThicknessControl : UserControl
{
    public Slider Slider => SizeSlider;
    public TextBlock ValueText => SizeText;
    public Ellipse PreviewDot => DotFill;
    public event EventHandler? ThicknessAdjusted;

    public StrokeThicknessControl()
    {
        InitializeComponent();
        SizeSlider.ValueChanged += (_, _) => UpdateValue();
        UpdateValue();
    }

    public void SetPreviewColor(Color color)
    {
        DotFill.Fill = new SolidColorBrush(color);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0) return;
        Adjust(e.Delta.Y);
        e.Handled = true;
    }

    public void Adjust(double delta)
    {
        if (delta == 0) return;
        double next = Math.Clamp(Math.Round(SizeSlider.Value + Math.Sign(delta)), SizeSlider.Minimum, SizeSlider.Maximum);
        if (Math.Abs(next - SizeSlider.Value) > 1e-6)
        {
            SizeSlider.Value = next;
            ThicknessAdjusted?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetRange(double min, double max)
    {
        if (max < min) max = min;
        SizeSlider.Minimum = min;
        SizeSlider.Maximum = max;
        double clamped = Math.Clamp(SizeSlider.Value, min, max);
        if (Math.Abs(clamped - SizeSlider.Value) > 1e-6)
            SizeSlider.Value = clamped;
        UpdateValue();
    }

    private void UpdateValue()
    {
        double value = SizeSlider.Value;
        double rounded = Math.Round(value);
        SizeText.Text = rounded.ToString();

        bool isZero = rounded <= 0;
        DotZero.IsVisible = isZero;
        DotFill.IsVisible = !isZero;
        if (!isZero)
        {
            double span = Math.Max(1.0, SizeSlider.Maximum - SizeSlider.Minimum);
            double ratio = Math.Clamp((value - SizeSlider.Minimum) / span, 0.0, 1.0);
            double diameter = Math.Round(4.0 + ratio * 12.0, 1);
            DotFill.Width = diameter;
            DotFill.Height = diameter;
        }
    }
}
