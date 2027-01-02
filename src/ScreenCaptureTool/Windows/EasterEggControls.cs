using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace ScreenCaptureTool.Windows;

/// <summary>「盲猜像素」单轮结果。</summary>
public readonly record struct BlindPixelRoundResult(
    int ActualWidth,
    int ActualHeight,
    int TargetWidth,
    int TargetHeight,
    int Score,
    string RankTitle,
    string RankComment);

/// <summary>
/// 轻量级彩纸粒子浮层：仅在调用 <see cref="Burst"/> 时启动 60fps 计时器，
/// 所有粒子消散或脱离视觉树后自动停止，平时零 CPU / 计时器占用。
/// </summary>
public sealed class ConfettiOverlayControl : Control
{
    private struct Particle
    {
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Size;
        public double Angle;
        public double AngularVelocity;
        public double Life;
        public bool IsCircle;
        public Color Color;
    }

    private static readonly Color[] Palette =
    [
        Color.Parse("#797EFE"),
        Color.Parse("#22C55E"),
        Color.Parse("#F59E0B"),
        Color.Parse("#38BDF8"),
        Color.Parse("#EC4899"),
        Color.Parse("#A855F7")
    ];

    private readonly List<Particle> _particles = new(96);
    private readonly Random _rng = new();
    private DispatcherTimer? _timer;

    public ConfettiOverlayControl()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public void Burst()
    {
        double w = Bounds.Width > 10 ? Bounds.Width : 800;
        double h = Bounds.Height > 10 ? Bounds.Height : 600;

        for (int i = 0; i < 90; i++)
        {
            bool fromLeft = (i & 1) == 0;
            _particles.Add(new Particle
            {
                X = (fromLeft ? w * 0.28 : w * 0.72) + (_rng.NextDouble() - 0.5) * 90,
                Y = h * 0.22 + _rng.NextDouble() * 48,
                Vx = (fromLeft ? 1 : -1) * (1.2 + _rng.NextDouble() * 4.8) + (_rng.NextDouble() - 0.5) * 3.6,
                Vy = -(5.2 + _rng.NextDouble() * 6.8),
                Size = 5 + _rng.NextDouble() * 5.5,
                Angle = _rng.NextDouble() * Math.PI * 2,
                AngularVelocity = (_rng.NextDouble() - 0.5) * 0.26,
                Life = 1.0,
                IsCircle = _rng.NextDouble() < 0.35,
                Color = Palette[i % Palette.Length]
            });
        }

        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled) _timer.Start();
        InvalidateVisual();
    }

    public void Stop()
    {
        if (_timer != null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }
        _particles.Clear();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        double h = Bounds.Height > 10 ? Bounds.Height : 600;
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Vy += 0.22;
            p.Vx *= 0.992;
            p.X += p.Vx;
            p.Y += p.Vy;
            p.Angle += p.AngularVelocity;
            p.Life -= 0.011;
            if (p.Life <= 0.02 || p.Y > h + 36)
            {
                _particles.RemoveAt(i);
            }
            else
            {
                _particles[i] = p;
            }
        }

        if (_particles.Count == 0)
        {
            _timer?.Stop();
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_particles.Count == 0) return;

        for (int i = 0; i < _particles.Count; i++)
        {
            var p = _particles[i];
            byte alpha = (byte)Math.Clamp(p.Life * 255, 0, 255);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, p.Color.R, p.Color.G, p.Color.B));
            var matrix = Matrix.CreateRotation(p.Angle) * Matrix.CreateTranslation(p.X, p.Y);
            using (context.PushTransform(matrix))
            {
                if (p.IsCircle)
                {
                    context.DrawEllipse(brush, null, default, p.Size * 0.36, p.Size * 0.36);
                }
                else
                {
                    context.DrawRectangle(brush, null, new Rect(-p.Size / 2, -p.Size * 0.3, p.Size, p.Size * 0.6));
                }
            }
        }
    }
}

/// <summary>
/// 「盲猜像素」交互画布：拖拽期间隐藏真实尺寸，松手后揭晓实测宽高并叠加目标绿色虚线框。
/// </summary>
public sealed class BlindPixelCanvasControl : Control
{
    public const double RulerSize = 18;

    private static readonly Color TargetGreen = Color.Parse("#22C55E");
    private static readonly SolidColorBrush TargetGreenBrush = new(TargetGreen);
    private static readonly SolidColorBrush ScrimBrush = new(Color.FromArgb(0x38, 0, 0, 0));
    private static readonly SolidColorBrush FallbackAccentBrush = new(Color.Parse("#797EFE"));
    private static readonly Pen TargetDashPen = new(TargetGreenBrush, 2, new DashStyle([6, 4], 0));
    private static readonly Typeface MonoTypeface = new("Consolas, Microsoft YaHei UI");
    private static readonly Typeface UiTypeface = new("Microsoft YaHei UI");

    private bool _showGrid = true;
    private bool _rainbowMode;
    private bool _isDragging;
    private Point _dragStart;
    private Rect? _selection;
    private double _rainbowPhase;
    private DispatcherTimer? _rainbowTimer;

    public bool ShowGrid
    {
        get => _showGrid;
        set
        {
            if (_showGrid == value) return;
            _showGrid = value;
            InvalidateVisual();
        }
    }

    public bool RainbowMode
    {
        get => _rainbowMode;
        set
        {
            if (_rainbowMode == value) return;
            _rainbowMode = value;
            UpdateRainbowTimer();
            InvalidateVisual();
        }
    }

    public Size TargetSize { get; private set; } = new(240, 150);
    public bool IsRevealed { get; private set; }

    public event Action<BlindPixelRoundResult>? RoundCompleted;

    public BlindPixelCanvasControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Cross);
        Focusable = true;
    }

    public void StartRound(double targetWidth, double targetHeight)
    {
        TargetSize = new Size(Math.Max(40, targetWidth), Math.Max(40, targetHeight));
        _selection = null;
        _isDragging = false;
        IsRevealed = false;
        InvalidateVisual();
    }

    public void StopAnimations()
    {
        if (_rainbowTimer != null)
        {
            _rainbowTimer.Stop();
            _rainbowTimer.Tick -= OnRainbowTick;
            _rainbowTimer = null;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopAnimations();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateRainbowTimer()
    {
        if (_rainbowMode)
        {
            if (_rainbowTimer == null)
            {
                _rainbowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                _rainbowTimer.Tick += OnRainbowTick;
            }
            if (!_rainbowTimer.IsEnabled) _rainbowTimer.Start();
        }
        else if (_rainbowTimer != null)
        {
            _rainbowTimer.Stop();
        }
    }

    private void OnRainbowTick(object? sender, EventArgs e)
    {
        _rainbowPhase += 0.12;
        if (_selection.HasValue)
        {
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (IsRevealed) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        _dragStart = ClampPoint(e.GetPosition(this));
        _selection = new Rect(_dragStart, new Size(0, 0));
        _isDragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDragging) return;

        var cur = ClampPoint(e.GetPosition(this));
        _selection = NormalizeRect(_dragStart, cur);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDragging) return;
        if (e.Pointer.Captured == this) e.Pointer.Capture(null);
        CompleteDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isDragging) CompleteDrag();
    }

    private void CompleteDrag()
    {
        _isDragging = false;
        if (!_selection.HasValue || _selection.Value.Width < 12 || _selection.Value.Height < 12)
        {
            _selection = null;
            InvalidateVisual();
            return;
        }

        var rect = _selection.Value;
        IsRevealed = true;

        double wErr = Math.Abs(rect.Width - TargetSize.Width) / Math.Max(1.0, TargetSize.Width);
        double hErr = Math.Abs(rect.Height - TargetSize.Height) / Math.Max(1.0, TargetSize.Height);
        int score = (int)Math.Clamp(Math.Round(100.0 - (wErr + hErr) * 50.0), 0, 100);
        var (rankTitle, rankComment) = RankOf(score);

        InvalidateVisual();
        RoundCompleted?.Invoke(new BlindPixelRoundResult(
            ActualWidth: (int)Math.Round(rect.Width),
            ActualHeight: (int)Math.Round(rect.Height),
            TargetWidth: (int)Math.Round(TargetSize.Width),
            TargetHeight: (int)Math.Round(TargetSize.Height),
            Score: score,
            RankTitle: rankTitle,
            RankComment: rankComment));
    }

    public static (string Title, string Comment) RankOf(int score)
    {
        if (score >= 97) return ("游标卡尺转世", "眼睛里是不是装了微距激光测距仪？");
        if (score >= 92) return ("人类像素眼", "设计师看了都想给你发个对齐勋章。");
        if (score >= 84) return ("黄金右手", "这手感，拉截图选框几乎指哪打哪。");
        if (score >= 70) return ("差不多先生", "肉眼看着挺像，放大一量全靠缘分。");
        return ("随缘抽象派", "没关系，艺术从来不被像素尺寸束缚。");
    }

    private Point ClampPoint(Point p)
    {
        double minX = Math.Min(RulerSize, Math.Max(0, Bounds.Width));
        double minY = Math.Min(RulerSize, Math.Max(0, Bounds.Height));
        double x = Math.Clamp(p.X, minX, Math.Max(minX, Bounds.Width));
        double y = Math.Clamp(p.Y, minY, Math.Max(minY, Bounds.Height));
        return new Point(x, y);
    }

    private static Rect NormalizeRect(Point a, Point b)
    {
        double left = Math.Min(a.X, b.X);
        double top = Math.Min(a.Y, b.Y);
        return new Rect(left, top, Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
    }

    private IBrush ResolveBrush(string key, IBrush fallback)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush b)
            return b;
        return fallback;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 2 || h <= 2) return;

        var bgBrush = ResolveBrush("SctInputBgBrush", Brushes.Transparent);
        var lineBrush = ResolveBrush("SctSoftBorderBrush", Brushes.Gray);
        var textBrush = ResolveBrush("SctTextPrimaryBrush", Brushes.Black);
        var mutedBrush = ResolveBrush("SctTextMutedBrush", Brushes.Gray);
        var cardBrush = ResolveBrush("SctCardFillBrush", Brushes.White);
        var accentBrush = ResolveBrush("SctAccentBrush", FallbackAccentBrush);

        context.FillRectangle(bgBrush, new Rect(0, 0, w, h));

        double r = RulerSize;
        if (_showGrid)
        {
            var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 128, 128, 128)), 1);
            for (double gx = r + 50; gx < w; gx += 50)
                context.DrawLine(gridPen, new Point(gx + 0.5, r), new Point(gx + 0.5, h));
            for (double gy = r + 50; gy < h; gy += 50)
                context.DrawLine(gridPen, new Point(r, gy + 0.5), new Point(w, gy + 0.5));
        }

        // 工程标尺（顶部 & 左侧 18px，10px 短刻度 / 50px 长刻度）
        context.FillRectangle(cardBrush, new Rect(0, 0, w, r));
        context.FillRectangle(cardBrush, new Rect(0, 0, r, h));
        var rulerBorderPen = new Pen(lineBrush, 1);
        context.DrawLine(rulerBorderPen, new Point(0, r + 0.5), new Point(w, r + 0.5));
        context.DrawLine(rulerBorderPen, new Point(r + 0.5, 0), new Point(r + 0.5, h));
        var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 113, 106, 125)), 1);
        for (double x = 20; x < w; x += 10)
        {
            double len = ((int)x - 20) % 50 == 0 ? 10 : 5;
            context.DrawLine(tickPen, new Point(x + 0.5, r), new Point(x + 0.5, r - len));
        }
        for (double y = 20; y < h; y += 10)
        {
            double len = ((int)y - 20) % 50 == 0 ? 10 : 5;
            context.DrawLine(tickPen, new Point(r, y + 0.5), new Point(r - len, y + 0.5));
        }

        double drawW = Math.Max(1, w - r);
        double drawH = Math.Max(1, h - r);

        if (!_selection.HasValue)
        {
            var hint = $"盲拉目标：{(int)Math.Round(TargetSize.Width)} × {(int)Math.Round(TargetSize.Height)} px（按住鼠标左键拖拽）";
            var ft = new FormattedText(hint, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, UiTypeface, 13, mutedBrush);
            context.DrawText(ft, new Point(r + (drawW - ft.Width) / 2, r + (drawH - ft.Height) / 2));
            return;
        }

        var rect = _selection.Value;
        // 选区外轻微暗幕（裁剪在标尺之内，不遮挡刻度线）
        if (rect.Top > r)
            context.FillRectangle(ScrimBrush, new Rect(r, r, drawW, rect.Top - r));
        if (rect.Bottom < h)
            context.FillRectangle(ScrimBrush, new Rect(r, rect.Bottom, drawW, h - rect.Bottom));
        if (rect.Left > r)
            context.FillRectangle(ScrimBrush, new Rect(r, rect.Top, rect.Left - r, rect.Height));
        if (rect.Right < w)
            context.FillRectangle(ScrimBrush, new Rect(rect.Right, rect.Top, w - rect.Right, rect.Height));

        // 选框边框（普通或 RGB 彩虹流动）
        IBrush strokeBrush = _rainbowMode
            ? BuildRainbowBrush(rect)
            : accentBrush;
        context.DrawRectangle(null, new Pen(strokeBrush, 2), rect);

        if (IsRevealed)
        {
            // 同左上角叠加绿色目标虚线框
            var targetRect = new Rect(rect.X, rect.Y, TargetSize.Width, TargetSize.Height);
            context.DrawRectangle(null, TargetDashPen, targetRect);

            DrawBadge(
                context,
                $"你的 {(int)Math.Round(rect.Width)} × {(int)Math.Round(rect.Height)}",
                new Point(rect.X, rect.Y - 28),
                cardBrush,
                textBrush,
                accentBrush,
                w,
                h);
            DrawBadge(
                context,
                $"目标 {(int)Math.Round(TargetSize.Width)} × {(int)Math.Round(TargetSize.Height)}（绿虚线）",
                new Point(targetRect.X, targetRect.Bottom + 6),
                cardBrush,
                TargetGreenBrush,
                TargetGreenBrush,
                w,
                h);
        }
        else
        {
            DrawBadge(
                context,
                "??? × ???",
                new Point(rect.Center.X - 40, rect.Y - 28),
                cardBrush,
                textBrush,
                lineBrush,
                w,
                h);
        }
    }

    private LinearGradientBrush BuildRainbowBrush(Rect rect)
    {
        double rx = Math.Cos(_rainbowPhase);
        double ry = Math.Sin(_rainbowPhase);
        var start = new RelativePoint(0.5 - rx * 0.5, 0.5 - ry * 0.5, RelativeUnit.Relative);
        var end = new RelativePoint(0.5 + rx * 0.5, 0.5 + ry * 0.5, RelativeUnit.Relative);
        return new LinearGradientBrush
        {
            StartPoint = start,
            EndPoint = end,
            GradientStops =
            [
                new GradientStop(Color.Parse("#FF5F6D"), 0.00),
                new GradientStop(Color.Parse("#FFC371"), 0.25),
                new GradientStop(Color.Parse("#47CF73"), 0.50),
                new GradientStop(Color.Parse("#38BDF8"), 0.75),
                new GradientStop(Color.Parse("#A78BFA"), 1.00)
            ]
        };
    }

    private static void DrawBadge(
        DrawingContext context,
        string text,
        Point preferred,
        IBrush bgBrush,
        IBrush fgBrush,
        IBrush borderBrush,
        double canvasW,
        double canvasH)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, MonoTypeface, 12, fgBrush);
        double bw = ft.Width + 16;
        double bh = 22;
        double x = Math.Clamp(preferred.X, RulerSize + 6, Math.Max(RulerSize + 6, canvasW - bw - 6));
        double y = Math.Clamp(preferred.Y, RulerSize + 6, Math.Max(RulerSize + 6, canvasH - bh - 6));
        var box = new Rect(x, y, bw, bh);
        context.DrawRectangle(bgBrush, new Pen(borderBrush, 1), box, 6, 6);
        context.DrawText(ft, new Point(x + 8, y + (bh - ft.Height) / 2));
    }
}
