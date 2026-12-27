#nullable enable

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ScreenCaptureTool.Core.Capture;

namespace ScreenCaptureTool.Controls;

/// <summary>
/// 图片翻译「流光潜译（Veil Sweep）」轻量覆盖层。
/// 1) 极淡紫灰薄雾（融合译图与画布）；
/// 2) 极细 OCR 识别框错峰微光呼吸（待译区呼吸、已进入替换区自然淡退）；
/// 3) 连续恒速柔和品牌紫扫光带（不随模型推理波动卡停，精修到位后轻掠一次收尾微光）。
/// 全程复用画刷、画笔与缓存矩形列表，零每帧 GC 分配、不拦截输入事件。
/// </summary>
public sealed class TranslationVeilOverlay : Control
{
    private readonly SolidColorBrush _mistBrush;
    private readonly LinearGradientBrush _bandBrush;
    private readonly SolidColorBrush _boxFillBrush;
    private readonly SolidColorBrush _boxStrokeBrush;
    private readonly Pen _boxPen;
    private readonly List<Rect> _sourceBoxes = new();

    private bool _active;
    private double _sweepProgress;
    private double _pulsePhase;
    private double _doneRatio;
    private bool _isFinishing;
    private double _finishProgress;
    private double _viewScale = 1.0;

    public TranslationVeilOverlay()
    {
        IsHitTestVisible = false;

        _mistBrush = new SolidColorBrush(Color.FromArgb(0x0C, 0x79, 0x7E, 0xFE));

        _bandBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.FromArgb(0x00, 0x79, 0x7E, 0xFE), 0.0),
                new GradientStop(Color.FromArgb(0x21, 0x79, 0x7E, 0xFE), 0.46),
                new GradientStop(Color.FromArgb(0x33, 0xA2, 0xA6, 0xFF), 0.54),
                new GradientStop(Color.FromArgb(0x12, 0x79, 0x7E, 0xFE), 0.78),
                new GradientStop(Color.FromArgb(0x00, 0x79, 0x7E, 0xFE), 1.0),
            }
        };

        _boxFillBrush = new SolidColorBrush(Color.FromArgb(0x0A, 0x79, 0x7E, 0xFE));
        _boxStrokeBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x79, 0x7E, 0xFE));
        _boxPen = new Pen(_boxStrokeBrush, 1.0);
    }

    /// <summary>缓存原始 OCR 框（图像像素坐标，按 Top 升序排列），Render 期间零分配。</summary>
    public void SetSourceBoxes(IReadOnlyList<OcrResultBox>? boxes)
    {
        _sourceBoxes.Clear();
        if (boxes == null || boxes.Count == 0) return;

        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i].Bounds;
            if (b.Width < 4f || b.Height < 4f) continue;
            _sourceBoxes.Add(new Rect(b.X, b.Y, b.Width, b.Height));
        }

        if (_sourceBoxes.Count > 1)
        {
            _sourceBoxes.Sort((a, b) =>
            {
                int cmp = a.Y.CompareTo(b.Y);
                return cmp != 0 ? cmp : a.X.CompareTo(b.X);
            });
        }
    }

    /// <summary>更新流光潜译状态并请求重绘。</summary>
    public void Update(
        bool active,
        double sweepProgress,
        double pulsePhase,
        double doneRatio,
        bool isFinishing,
        double finishProgress,
        double viewScale)
    {
        _active = active;
        _sweepProgress = sweepProgress;
        _pulsePhase = pulsePhase;
        _doneRatio = Math.Clamp(doneRatio, 0.0, 1.0);
        _isFinishing = isFinishing;
        _finishProgress = Math.Clamp(finishProgress, 0.0, 1.0);
        _viewScale = viewScale > 0.01 ? viewScale : 1.0;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!_active) return;

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 2 || h <= 2) return;

        // 1) 极淡紫灰薄雾（收尾期平滑淡出）
        double mistOpacity = _isFinishing ? Math.Clamp(1.0 - _finishProgress, 0.0, 1.0) : 1.0;
        if (mistOpacity > 0.01)
        {
            using (context.PushOpacity(mistOpacity))
            {
                context.FillRectangle(_mistBrush, new Rect(0, 0, w, h));
            }
        }

        // 2) 极细 OCR 识别框错峰微光呼吸
        double globalBoxFade = _isFinishing ? Math.Clamp(1.0 - _finishProgress * 2.2, 0.0, 1.0) : 1.0;
        int boxCount = _sourceBoxes.Count;
        if (boxCount > 0 && globalBoxFade > 0.01)
        {
            double strokeW = Math.Clamp(1.05 / Math.Max(0.2, _viewScale), 1.0, 3.2);
            double cornerR = Math.Clamp(strokeW * 3.0, 3.0, 8.0);
            _boxPen.Thickness = strokeW;

            double denom = boxCount > 1 ? (boxCount - 1) : 1.0;
            double completedCutoff = _doneRatio * 0.92;
            for (int i = 0; i < boxCount; i++)
            {
                double idxRatio = i / denom;
                // 已大致进入流式替换区的框自然淡退，避免挡住新译出的文字
                double boxFade = _doneRatio <= 0.0
                    ? 1.0
                    : idxRatio < completedCutoff
                        ? Math.Clamp(1.0 - (completedCutoff - idxRatio) * 3.6, 0.08, 1.0)
                        : 1.0;
                double fade = boxFade * globalBoxFade;
                if (fade <= 0.02) continue;

                double wave = 0.5 + 0.5 * Math.Sin(_pulsePhase - idxRatio * 2.4);
                byte strokeAlpha = (byte)Math.Clamp((0.18 + 0.28 * wave) * fade * 255.0, 0, 255);
                byte fillAlpha = (byte)Math.Clamp((0.025 + 0.040 * wave) * fade * 255.0, 0, 255);

                _boxStrokeBrush.Color = Color.FromArgb(strokeAlpha, 0x79, 0x7E, 0xFE);
                _boxFillBrush.Color = Color.FromArgb(fillAlpha, 0x79, 0x7E, 0xFE);

                var rect = _sourceBoxes[i];
                var rr = new RoundedRect(rect, cornerR, cornerR);
                context.DrawRectangle(_boxFillBrush, _boxPen, rr);
            }
        }

        // 3) 连续恒速柔和品牌紫扫光带（不随推理速度卡停）
        double t = _isFinishing ? _finishProgress : _sweepProgress;
        t = Math.Clamp(t, 0.0, 1.0);
        double bandH = Math.Clamp(h * 0.22, 64.0, 260.0);
        double bandY = -bandH + t * (h + bandH * 2.0);

        double edgeFade;
        if (t < 0.14) edgeFade = t / 0.14;
        else if (t > 0.86) edgeFade = (1.0 - t) / 0.14;
        else edgeFade = 1.0;
        double bandOpacity = _isFinishing ? edgeFade * 0.92 : edgeFade;

        if (bandOpacity > 0.01)
        {
            using (context.PushOpacity(bandOpacity))
            {
                context.FillRectangle(_bandBrush, new Rect(0, bandY, w, bandH));
            }
        }
    }
}
