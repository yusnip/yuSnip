using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenCaptureTool.Core.Capture.Annotations;
using ScreenCaptureTool.Core.Translation;

namespace ScreenCaptureTool.Controls;

/// <summary>截图与贴图的模糊/马赛克/消除共用参数控件；物理强度换算由 BlurIntensityMapper 负责，消除精度独立于翻译设置。</summary>
public partial class BlurIntensityControl : UserControl
{
    private bool _allowEraseMode = true;
    private bool _isEraseMode;
    private bool _suppressEvents;
    private bool _enteringErase;
    private DispatcherTimer? _softnessTipTimer;

    public Slider Slider => IntensitySlider;
    public TextBlock ValueText => IntensityText;
    public Slider EraseBrushSizeSlider => EraseSizeSlider;
    public Slider BlurBrushSizeSlider => BlurSizeSlider;
    public BlurMode Mode { get; private set; } = BlurMode.Mosaic;
    public BlurGestureMode BlurGestureMode { get; private set; } = BlurGestureMode.Rectangle;
    public int BlurBrushSize => Math.Clamp((int)Math.Round(BlurSizeSlider.Value), 8, 120);
    public bool IsEraseMode => _allowEraseMode && _isEraseMode;
    public InpaintGestureMode EraseGestureMode { get; private set; } = InpaintGestureMode.Brush;
    public int EraseBrushSize => Math.Clamp((int)Math.Round(EraseSizeSlider.Value), 8, 120);
    public int EraseEdgeSoftness { get; private set; } = 35;
    public InpaintQuality EraseQuality { get; private set; } = InpaintQuality.Standard;

    public bool AllowEraseMode
    {
        get => _allowEraseMode;
        set
        {
            if (_allowEraseMode == value) return;
            _allowEraseMode = value;
            EraseButton.IsVisible = value;
            if (!value && _isEraseMode)
            {
                _isEraseMode = false;
                UpdateVisuals();
                LayoutChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public event EventHandler? ModeChanged;
    public event EventHandler? BlurGestureSettingsChanged;
    public event EventHandler? EraseSettingsChanged;
    public event EventHandler? LayoutChanged;
    public event Func<Task<bool>>? BeforeEnterEraseModeAsync;

    public void SyncMode(BlurMode mode)
    {
        Mode = mode;
        UpdateVisuals();
    }

    public void SyncEraseMode(bool isErase)
    {
        bool next = _allowEraseMode && isErase;
        if (_isEraseMode == next)
        {
            UpdateVisuals();
            return;
        }
        _isEraseMode = next;
        UpdateVisuals();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SyncBlurGestureSettings(BlurGestureMode gestureMode, int brushSize)
    {
        _suppressEvents = true;
        try
        {
            BlurGestureMode = gestureMode;
            BlurSizeSlider.Value = Math.Clamp(brushSize, 8, 120);
            BlurSizeText.Text = BlurBrushSize.ToString();
            UpdateVisuals();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    public void SyncEraseSettings(InpaintGestureMode gestureMode, int brushSize, InpaintQuality quality, int edgeSoftness = 35)
    {
        _suppressEvents = true;
        try
        {
            EraseGestureMode = gestureMode;
            EraseQuality = quality;
            EraseEdgeSoftness = Math.Clamp(edgeSoftness, 0, 100);
            EraseSizeSlider.Value = Math.Clamp(brushSize, 8, 120);
            EraseSizeText.Text = EraseBrushSize.ToString();
            UpdateVisuals();
            UpdateSoftnessDotVisual();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void UpdateVisuals()
    {
        bool erase = IsEraseMode;
        BlurButton.Classes.Set("active", !erase && Mode == BlurMode.Blur);
        MosaicButton.Classes.Set("active", !erase && Mode == BlurMode.Mosaic);
        EraseButton.Classes.Set("active", erase);
        BlurStrengthPanel.IsVisible = !erase;
        BlurRectButton.Classes.Set("active", BlurGestureMode == BlurGestureMode.Rectangle);
        BlurBrushButton.Classes.Set("active", BlurGestureMode == BlurGestureMode.Brush);
        BlurBrushSizePanel.IsVisible = BlurGestureMode == BlurGestureMode.Brush;
        EraseOptionsPanel.IsVisible = erase;

        EraseBrushButton.Classes.Set("active", EraseGestureMode == InpaintGestureMode.Brush);
        EraseRectButton.Classes.Set("active", EraseGestureMode == InpaintGestureMode.Rectangle);
        EraseBrushSizePanel.IsVisible = EraseGestureMode == InpaintGestureMode.Brush;

        EraseQualityFastButton.Classes.Set("active", EraseQuality == InpaintQuality.Fast);
        EraseQualityStandardButton.Classes.Set("active", EraseQuality == InpaintQuality.Standard);
        EraseQualityUltraButton.Classes.Set("active", EraseQuality == InpaintQuality.Ultra);
    }

    private void OnBlurClick(object? sender, RoutedEventArgs e) => SelectBlurMode(BlurMode.Blur, e);
    private void OnMosaicClick(object? sender, RoutedEventArgs e) => SelectBlurMode(BlurMode.Mosaic, e);

    private void OnBlurRectClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (BlurGestureMode == BlurGestureMode.Rectangle) return;
        BlurGestureMode = BlurGestureMode.Rectangle;
        UpdateVisuals();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        BlurGestureSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnBlurBrushClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (BlurGestureMode == BlurGestureMode.Brush) return;
        BlurGestureMode = BlurGestureMode.Brush;
        UpdateVisuals();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        BlurGestureSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SelectBlurMode(BlurMode mode, RoutedEventArgs e)
    {
        e.Handled = true;
        bool wasErase = _isEraseMode;
        _isEraseMode = false;
        Mode = mode;
        UpdateVisuals();
        if (wasErase) LayoutChanged?.Invoke(this, EventArgs.Empty);
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void OnEraseClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!_allowEraseMode || _enteringErase) return;
        if (_isEraseMode) return;

        if (BeforeEnterEraseModeAsync is { } guard)
        {
            _enteringErase = true;
            bool ok;
            try
            {
                ok = await guard();
            }
            catch
            {
                ok = false;
            }
            finally
            {
                _enteringErase = false;
            }
            if (!ok) return;
        }

        _isEraseMode = true;
        UpdateVisuals();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEraseBrushClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (EraseGestureMode == InpaintGestureMode.Brush) return;
        EraseGestureMode = InpaintGestureMode.Brush;
        UpdateVisuals();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        EraseSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEraseRectClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (EraseGestureMode == InpaintGestureMode.Rectangle) return;
        EraseGestureMode = InpaintGestureMode.Rectangle;
        UpdateVisuals();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        EraseSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEraseQualityFastClick(object? sender, RoutedEventArgs e) => SelectEraseQuality(InpaintQuality.Fast, e);
    private void OnEraseQualityStandardClick(object? sender, RoutedEventArgs e) => SelectEraseQuality(InpaintQuality.Standard, e);
    private void OnEraseQualityUltraClick(object? sender, RoutedEventArgs e) => SelectEraseQuality(InpaintQuality.Ultra, e);

    private void OnEraseSoftnessClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        int next = EraseEdgeSoftness < 20 ? 35
            : EraseEdgeSoftness < 55 ? 70
            : EraseEdgeSoftness < 85 ? 100
            : 0;
        SetEraseEdgeSoftness(next);
    }

    private void OnEraseSoftnessWheel(object? sender, PointerWheelEventArgs e)
    {
        e.Handled = true;
        int step = e.Delta.Y > 0 ? 10 : -10;
        SetEraseEdgeSoftness(EraseEdgeSoftness + step);
        ShowSoftnessTooltipBriefly();
    }

    private void ShowSoftnessTooltipBriefly()
    {
        ToolTip.SetIsOpen(EraseSoftnessButton, true);
        if (_softnessTipTimer == null)
        {
            _softnessTipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _softnessTipTimer.Tick += (_, _) =>
            {
                _softnessTipTimer?.Stop();
                ToolTip.SetIsOpen(EraseSoftnessButton, false);
            };
        }
        _softnessTipTimer.Stop();
        _softnessTipTimer.Start();
    }

    private void SetEraseEdgeSoftness(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        if (EraseEdgeSoftness == clamped)
        {
            UpdateSoftnessDotVisual();
            return;
        }
        EraseEdgeSoftness = clamped;
        UpdateSoftnessDotVisual();
        if (!_suppressEvents)
            EraseSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSoftnessDotVisual()
    {
        Color color = Color.FromRgb(42, 42, 48);
        if (this.TryFindResource("SctIconBrush", ActualThemeVariant, out object? res) && res is ISolidColorBrush sb)
            color = sb.Color;

        double t = EraseEdgeSoftness / 100.0;
        double coreStop = 0.62 - 0.44 * t;
        double outerStop = 0.65 + 0.35 * t;
        Color transparent = Color.FromArgb(0, color.R, color.G, color.B);

        EraseSoftnessDot.Fill = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(color, 0.0),
                new GradientStop(color, coreStop),
                new GradientStop(transparent, outerStop),
                new GradientStop(transparent, 1.0),
            }
        };

        string tier = EraseEdgeSoftness < 20 ? "硬边"
            : EraseEdgeSoftness < 55 ? "微柔"
            : EraseEdgeSoftness < 85 ? "柔边"
            : "极柔";
        ToolTip.SetTip(EraseSoftnessButton, $"边缘柔化：{EraseEdgeSoftness}%（{tier}）· 滚轮调节 / 点击切换");
    }

    private void SelectEraseQuality(InpaintQuality quality, RoutedEventArgs e)
    {
        e.Handled = true;
        if (EraseQuality == quality) return;
        EraseQuality = quality;
        UpdateVisuals();
        EraseSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public BlurIntensityControl()
    {
        InitializeComponent();
        UpdateVisuals();
        UpdateSoftnessDotVisual();
        AttachedToVisualTree += (_, _) => UpdateSoftnessDotVisual();
        DetachedFromVisualTree += (_, _) =>
        {
            _softnessTipTimer?.Stop();
            ToolTip.SetIsOpen(EraseSoftnessButton, false);
        };
        ActualThemeVariantChanged += (_, _) => UpdateSoftnessDotVisual();
        EraseSoftnessButton.PointerWheelChanged += OnEraseSoftnessWheel;
        IntensitySlider.ValueChanged += (_, _) =>
            IntensityText.Text = Math.Round(IntensitySlider.Value).ToString();
        BlurSizeSlider.ValueChanged += (_, _) =>
        {
            BlurSizeText.Text = BlurBrushSize.ToString();
            if (!_suppressEvents)
                BlurGestureSettingsChanged?.Invoke(this, EventArgs.Empty);
        };
        EraseSizeSlider.ValueChanged += (_, _) =>
        {
            EraseSizeText.Text = EraseBrushSize.ToString();
            if (!_suppressEvents)
                EraseSettingsChanged?.Invoke(this, EventArgs.Empty);
        };
    }
}
